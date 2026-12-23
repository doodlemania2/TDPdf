namespace TDPdf.Services
{
    /// <summary>
    /// Files another launch handed to this window, opened one at a time: starting an open cancels the one in
    /// progress. They wait for the start-up file, and while a session is being restored, because the restore
    /// opens files too. They do not wait while the restore is only looking for its files, which an offline
    /// share can hold up for a long time. For one thread (the UI thread).
    /// </summary>
    internal sealed class ForwardedOpenQueue(Func<string?, int?, Task> open)
    {
        private readonly Queue<(string? Path, int? Page)> _waiting = new();
        private Task _running = Task.CompletedTask;
        private bool _started, _held, _busy;

        public int Count => _waiting.Count;

        public void Add(string? path, int? page)
        {
            _waiting.Enqueue((path, page));
            Pump();
        }

        /// <summary>The start-up file is done: from now on files are opened as they come.</summary>
        public void Start()
        {
            _started = true;
            Pump();
        }

        /// <summary>Starts no more files until <see cref="Resume"/>. Completes when the one being opened is done.</summary>
        public Task HoldAsync()
        {
            _held = true;
            return _running;
        }

        public void Resume()
        {
            _held = false;
            Pump();
        }

        /// <summary>Empties the queue without opening anything.</summary>
        public List<(string? Path, int? Page)> TakeAll()
        {
            var all = _waiting.ToList();
            _waiting.Clear();
            return all;
        }

        private async void Pump()
        {
            if (!_started || _held || _busy || _waiting.Count == 0) return;
            _busy = true;
            var done = new TaskCompletionSource();
            _running = done.Task;
            try
            {
                while (!_held && _waiting.TryDequeue(out var next)) await open(next.Path, next.Page);
            }
            finally
            {
                _busy = false;
                done.SetResult();
            }
        }
    }
}
