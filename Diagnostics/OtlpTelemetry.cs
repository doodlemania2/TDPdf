using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace TDPdf.Diagnostics
{
    /// <summary>
    /// OTLP export to the self-hosted collector — the sole telemetry destination behind
    /// <see cref="Telemetry"/> since Application Insights was retired in 1.24.0.0.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Everything here is sanitised on the way in.</b> <see cref="Telemetry"/> owns scrubbing
    /// and calls this class with values that have already been through <see cref="Sanitizer"/>.
    /// That ordering is deliberate and must not be inverted: OpenTelemetry's exception helpers
    /// (<c>Activity.RecordException</c>, the <c>ILogger</c> exception overloads) serialise
    /// <c>Exception.Message</c> and <c>StackTrace</c> verbatim, and TDPdf's exception text
    /// routinely contains the path of the document being worked on. This class therefore never
    /// touches an <see cref="Exception"/> object — it takes strings that are already clean.
    /// </para>
    /// <para>
    /// <b>Resource attributes are the contract.</b> Staging and production post to the same
    /// collector; the attributes are the only thing separating apps and environments.
    /// <c>service.name</c> is fixed at <c>tdpdf</c> and must never change — it is the key SigNoz
    /// groups on.
    /// </para>
    /// </remarks>
    internal static class OtlpTelemetry
    {
        /// <summary>Fixed for the life of the app. See the remarks — never change this.</summary>
        private const string ServiceName = "tdpdf";

        private const string ServiceNamespace = "stfoa";

        private static readonly object s_lock = new();
        private static TracerProvider? s_tracerProvider;
        private static ILoggerFactory? s_loggerFactory;
        private static ILogger? s_logger;
        private static ActivitySource? s_activitySource;
        private static MeterProvider? s_meterProvider;
        private static Meter? s_meter;
        private static Counter<long>? s_starts;
        private static Counter<long>? s_crashes;

        public static bool IsEnabled { get; private set; }

        /// <summary>
        /// Best-effort start. A missing or malformed destination leaves this disabled and every
        /// method a no-op — the same contract <see cref="Telemetry"/> offers.
        /// </summary>
        public static void Initialize(string appVersion, string environment, string sessionId)
        {
            try
            {
                lock (s_lock)
                {
                    if (IsEnabled) return;

                    var otlp = TelemetryConfig.TryResolveOtlp();
                    if (otlp is null) return;

                    var (endpoint, token) = otlp.Value;

                    EnableDiskRetry();

                    var resource = ResourceBuilder.CreateDefault()
                        .AddService(serviceName: ServiceName, serviceVersion: appVersion)
                        .AddAttributes(new Dictionary<string, object>
                        {
                            ["service.namespace"] = ServiceNamespace,
                            // Both spellings on purpose: deployment.environment is what the SigNoz
                            // environment filter reads, deployment.environment.name is the current
                            // OpenTelemetry semantic convention. Each costs nothing and one of them
                            // is always the one a given tool wants.
                            ["deployment.environment"] = environment,
                            ["deployment.environment.name"] = environment,
                            // Resource rather than per-record: it is constant for the process, and
                            // as a resource attribute SigNoz can group and count sessions directly.
                            ["session.id"] = sessionId,
                            // The one identifying field in the payload, and the one that makes a
                            // report actionable: it separates a single faulty machine from a
                            // fleet-wide regression. Carried by Application Insights until it was
                            // retired in 1.24.0.0 — the classic SDK populated it by default, the
                            // OpenTelemetry default resource does not, so it is set explicitly
                            // here rather than being lost with the destination. Disclosed under
                            // "Device name" in PRIVACY.md; do not add one without the other.
                            ["host.name"] = ResolveHostName(),
                        });

                    // Metrics leave session.id out: it is new on every launch, and as a metric
                    // attribute it would open a fresh time series each time TDPdf starts.
                    // host.name stays, because delta points from two machines need separate series.
                    var metricResource = ResourceBuilder.CreateDefault()
                        .AddService(serviceName: ServiceName, serviceVersion: appVersion,
                                    autoGenerateServiceInstanceId: false)
                        .AddAttributes(new Dictionary<string, object>
                        {
                            ["service.namespace"] = ServiceNamespace,
                            ["deployment.environment"] = environment,
                            ["deployment.environment.name"] = environment,
                            ["host.name"] = ResolveHostName(),
                        });

                    void Configure(OtlpExporterOptions o, string signalPath)
                    {
                        o.Endpoint = new Uri($"{endpoint}/v1/{signalPath}");
                        // HTTP, not gRPC. The collector is reached through a Cloudflare Tunnel that
                        // carries HTTP only — with the default gRPC protocol the exporter fails
                        // silently and simply never appears in SigNoz.
                        o.Protocol = OtlpExportProtocol.HttpProtobuf;
                        o.Headers = $"Authorization=Bearer {token}";
                    }

                    s_loggerFactory = LoggerFactory.Create(b =>
                    {
                        b.AddOpenTelemetry(o =>
                        {
                            o.SetResourceBuilder(resource);
                            // Attributes carry the meaning here; the formatted message is just the
                            // event name, so shipping the template as well would double the volume
                            // for nothing.
                            o.IncludeFormattedMessage = true;
                            o.ParseStateValues = true;
                            o.AddOtlpExporter(oo => Configure(oo, "logs"));
                        });
                        b.SetMinimumLevel(LogLevel.Information);
                    });
                    s_logger = s_loggerFactory.CreateLogger(ServiceName);

                    s_activitySource = new ActivitySource(ServiceName, appVersion);
                    s_tracerProvider = Sdk.CreateTracerProviderBuilder()
                        .SetResourceBuilder(resource)
                        .AddSource(ServiceName)
                        .AddOtlpExporter(o => Configure(o, "traces"))
                        .Build();

                    // Delta, not cumulative: a desktop process is short-lived, so each start and
                    // crash is sent once and the backend adds them up.
                    s_meterProvider = Sdk.CreateMeterProviderBuilder()
                        .SetResourceBuilder(metricResource)
                        .AddMeter(ServiceName)
                        .AddOtlpExporter((o, reader) =>
                        {
                            Configure(o, "metrics");
                            reader.TemporalityPreference = MetricReaderTemporalityPreference.Delta;
                            reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 60_000;
                        })
                        .Build();
                    s_meter = new Meter(ServiceName, appVersion);
                    s_starts = s_meter.CreateCounter<long>("tdpdf.app.starts");
                    s_crashes = s_meter.CreateCounter<long>("tdpdf.app.crashes");
                    // A zero point, so "no crashes" can be told apart from "not reported".
                    s_crashes.Add(0);

                    IsEnabled = true;
                }
            }
            catch
            {
                // Never let telemetry setup break startup.
                IsEnabled = false;
                Shutdown();
            }
        }

        /// <summary>
        /// The machine name, or <c>"unknown"</c> when the host will not tell us. Never throws:
        /// a resource attribute that cannot be resolved must degrade to a placeholder rather than
        /// take the whole telemetry pipeline down with it.
        /// </summary>
        private static string ResolveHostName()
        {
            try
            {
                string name = Environment.MachineName;
                return string.IsNullOrWhiteSpace(name) ? "unknown" : name;
            }
            catch { return "unknown"; }
        }

        /// <summary>
        /// Turns on the exporter's on-disk retry queue, so telemetry raised while the collector is
        /// unreachable is persisted and sent when connectivity returns instead of being dropped.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This matters far more here than it would for a server. TDPdf runs on laptops: offline,
        /// captive-portal wifi and VPN-off are the normal state, not an incident. Without this,
        /// every event raised away from the network is lost silently, and the fleet's telemetry
        /// quietly under-reports exactly the users who are travelling.
        /// </para>
        /// <para>
        /// The queue is a directory of serialised OTLP batches. Setting the path is what enables
        /// the feature — the exporter derives EnableDiskRetry from its presence — and the storage
        /// engine ships inside the exporter package, so no extra dependency is involved. The
        /// variable is read when the providers are built, which is why this runs first.
        /// </para>
        /// <para>
        /// <b>This reverses the "no on-disk buffering" rule</b> the retired Application Insights
        /// channel was held to, and the reversal is deliberate: everything written here has already
        /// been through <see cref="Sanitizer"/>, so the queue holds event names and scrubbed text
        /// rather than document paths. It lives under the user's own
        /// LocalApplicationData, is disclosed in PRIVACY.md, and is deleted along with the rest of
        /// that folder. What it buys is that a crash report raised on a plane still arrives.
        /// </para>
        /// <para>
        /// Note the limit: this retries batches whose <em>send</em> failed. A batch still sitting in
        /// the in-memory processor when the process is killed is not covered — closing that gap for
        /// crash records specifically is what the on-disk crash log replay is for.
        /// </para>
        /// </remarks>
        private static void EnableDiskRetry()
        {
            try
            {
                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TDPdf", "telemetry-spool");
                System.IO.Directory.CreateDirectory(dir);
                Environment.SetEnvironmentVariable(
                    "OTEL_DOTNET_EXPERIMENTAL_OTLP_DISK_RETRY_DIRECTORY_PATH", dir);
            }
            catch
            {
                // A read-only or redirected profile just means no queue — export still works while
                // the collector is reachable, which is strictly better than failing to start.
            }
        }

        /// <summary>
        /// One event as a log record. <paramref name="properties"/> must already be scrubbed.
        /// </summary>
        public static void TrackEvent(string name, IDictionary<string, string>? properties)
        {
            if (!IsEnabled || s_logger is null) return;
            try
            {
                var state = new List<KeyValuePair<string, object?>>(( properties?.Count ?? 0) + 1)
                {
                    // The conventional attribute for a log record that represents an event, which
                    // is what every one of TDPdf's TrackEvent calls actually is.
                    new("event.name", name),
                };
                if (properties is not null)
                    foreach (var kv in properties)
                        state.Add(new KeyValuePair<string, object?>(kv.Key, kv.Value));

                s_logger.Log(LogLevel.Information, default, state, null, (_, _) => name);
            }
            catch { /* swallow — telemetry never breaks the app */ }
        }

        /// <summary>
        /// A completed operation as a span, so SigNoz can compute latency percentiles natively
        /// rather than us pre-aggregating. The operation has already finished by the time we are
        /// called, so start and end are set explicitly from the measured duration.
        /// </summary>
        public static void TrackOperation(string name, double durationMs, bool success,
                                          IDictionary<string, string>? properties)
        {
            if (!IsEnabled || s_activitySource is null) return;
            try
            {
                var end = DateTime.UtcNow;
                var start = end.AddMilliseconds(-Math.Max(0, durationMs));

                using var activity = s_activitySource.StartActivity(
                    name, ActivityKind.Internal, parentContext: default,
                    startTime: start);
                if (activity is null) return;   // no listener — nothing sampled this source

                activity.SetTag("operation.success", success);
                if (properties is not null)
                    foreach (var kv in properties)
                        activity.SetTag(kv.Key, kv.Value);

                activity.SetStatus(success ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
                activity.SetEndTime(end);
            }
            catch { /* swallow */ }
        }

        /// <summary>
        /// Opens an operation span that stays current until <see cref="EndOperation"/>, so any
        /// event or crash logged inside it carries the span's trace and span ids (the OpenTelemetry
        /// logger reads <see cref="Activity.Current"/>). Returns null when telemetry is off or
        /// nothing listens, and <see cref="EndOperation"/> accepts that.
        /// </summary>
        public static Activity? BeginOperation(string name)
        {
            if (!IsEnabled || s_activitySource is null) return null;
            try { return s_activitySource.StartActivity(name, ActivityKind.Internal); }
            catch { return null; }
        }

        /// <summary>
        /// Closes a span from <see cref="BeginOperation"/> with the measured outcome and restores
        /// the previous current activity.
        /// </summary>
        public static void EndOperation(Activity? activity, bool success,
                                        IDictionary<string, string>? properties)
        {
            if (activity is null) return;
            try
            {
                activity.SetTag("operation.success", success);
                if (properties is not null)
                    foreach (var kv in properties)
                        activity.SetTag(kv.Key, kv.Value);
                activity.SetStatus(success ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            }
            catch { /* swallow */ }
            finally { activity.Dispose(); }
        }

        /// <summary>
        /// A crash as an ERROR log record carrying the OpenTelemetry exception attributes.
        /// </summary>
        /// <remarks>
        /// Takes pre-scrubbed strings rather than an <see cref="Exception"/> precisely so the
        /// unscrubbed message and stack trace cannot reach the wire. See the class remarks.
        /// <para>
        /// <paramref name="replayed"/> marks a record drained from <see cref="CrashSpool"/> rather
        /// than one raised in this session. It matters because the resource attributes — session.id
        /// above all — describe the session doing the REPORTING, not the one that died. Without the
        /// marker, "crashes per session" attributes an old crash to a healthy launch. This used to
        /// ride only the Application Insights event; it is carried here since that destination was
        /// retired in 1.24.0.0.
        /// </para>
        /// </remarks>
        public static void TrackCrash(string exceptionType, string scrubbedMessage,
                                      string scrubbedStackTrace, string source, bool recoverable,
                                      string groupingKey, bool replayed = false,
                                      string? crashTimeUtc = null)
        {
            if (!IsEnabled || s_logger is null) return;
            try
            {
                var state = new List<KeyValuePair<string, object?>>
                {
                    new("event.name", "Crash"),
                    new("exception.type", exceptionType),
                    new("exception.message", scrubbedMessage),
                    new("exception.stacktrace", scrubbedStackTrace),
                    new("crash.source", source),
                    new("crash.recoverable", recoverable),
                    new("crash.grouping_key", groupingKey),
                };
                if (replayed)
                {
                    state.Add(new KeyValuePair<string, object?>("crash.replayed", true));
                    if (!string.IsNullOrEmpty(crashTimeUtc))
                        state.Add(new KeyValuePair<string, object?>("crash.time_utc", crashTimeUtc));
                }
                s_logger.Log(LogLevel.Error, default, state, null, (_, _) => "Crash");
            }
            catch { /* swallow */ }
        }

        /// <summary>Counts one interactive launch in <c>tdpdf.app.starts</c>.</summary>
        public static void CountStart()
        {
            try { s_starts?.Add(1); } catch { /* swallow */ }
        }

        /// <summary>
        /// Counts one crash that ended the app in <c>tdpdf.app.crashes</c>. Called only when a
        /// spooled record is replayed, which happens once per record, so a crash is never counted
        /// both by the run that died and by the one after it.
        /// </summary>
        public static void CountCrash()
        {
            try { s_crashes?.Add(1); } catch { /* swallow */ }
        }

        /// <summary>
        /// Bounded flush of the span and metric pipelines before shutdown. A crash calls only this,
        /// so without it a run that dies in its first minute would lose its counts.
        /// </summary>
        /// <remarks>
        /// Spans can be force-flushed directly. Log records cannot: this build drives them through
        /// an <see cref="ILoggerFactory"/>, which exposes no ForceFlush — their batch is drained by
        /// disposing the factory, which <see cref="Shutdown"/> does. So the exit path must be
        /// Flush() THEN Shutdown(), which is what <see cref="Telemetry"/> does. Calling Flush()
        /// alone and then killing the process would lose buffered log records, crash records
        /// included.
        /// </remarks>
        public static void Flush(int timeoutMs = 2000)
        {
            if (!IsEnabled) return;
            try { s_tracerProvider?.ForceFlush(timeoutMs); } catch { /* swallow */ }
            try { s_meterProvider?.ForceFlush(timeoutMs); } catch { /* swallow */ }
        }

        /// <summary>
        /// Stops export and releases every pipeline. Idempotent, bounded, and never throws. True when
        /// the pipelines drained inside the time limit, so nothing is left in memory unsent.
        /// </summary>
        public static bool Shutdown(int timeoutMs = 2000)
        {
            ILoggerFactory? loggerFactory;
            TracerProvider? tracerProvider;
            ActivitySource? activitySource;
            MeterProvider? meterProvider;
            Meter? meter;
            lock (s_lock)
            {
                IsEnabled = false;
                loggerFactory = s_loggerFactory;
                tracerProvider = s_tracerProvider;
                activitySource = s_activitySource;
                meterProvider = s_meterProvider;
                meter = s_meter;
                s_loggerFactory = null;
                s_logger = null;
                s_tracerProvider = null;
                s_activitySource = null;
                s_meterProvider = null;
                s_meter = null;
                s_starts = null;
                s_crashes = null;
            }

            try
            {
                return Task.Run(() =>
                {
                    try { loggerFactory?.Dispose(); } catch { /* swallow */ }
                    try { tracerProvider?.Dispose(); } catch { /* swallow */ }
                    try { activitySource?.Dispose(); } catch { /* swallow */ }
                    try { meterProvider?.Dispose(); } catch { /* swallow */ }
                    try { meter?.Dispose(); } catch { /* swallow */ }
                }).Wait(Math.Max(0, timeoutMs));
            }
            catch { return false; }
        }
    }
}
