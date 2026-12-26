#!/usr/bin/env python3
"""
Publishes a release on the public GitHub mirror from the signed files in public blob storage.
Run by .github/workflows/public-release.yml, which fetches this one file from the tag it releases,
so it uses the standard library only and imports nothing else from the repository.

    public_release.py --tag v1.2.3.4 --sha <commit on main> --work <dir>
    public_release.py --self-test

Environment: GH_TOKEN, GITHUB_REPOSITORY. Needs osslsigncode.

Storage holds what Forgejo's release job uploaded, SHA256SUMS.txt last. Checksums from the same
place cannot prove who made the files, so: the exe must carry our Authenticode signature and the
tag's version, the notices must be the tag's own file, and every file in the source zip must be a
file of the tag. The SBOM has nothing to compare with. Any doubt publishes nothing.
"""
import argparse
import hashlib
import json
import os
import re
import struct
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile

STORAGE = "https://tdpdfreleases.blob.core.windows.net/releases"
API = "https://api.github.com"
SUMS = "SHA256SUMS.txt"
NOTICES = "THIRD-PARTY-NOTICES.md"
PUBLISHER = "The Doodle Project"
WAIT_SECONDS = 3 * 3600
MB = 1 << 20

# Microsoft Identity Verification Root Certificate Authority 2020, the root of Azure Artifact Signing
# and of its timestamps. From https://www.microsoft.com/pkiops/certs/ ; Microsoft publishes its SHA-1
# thumbprint f40042e2e5f7e8ef8189fed15519aece42c3bfa2 on https://www.microsoft.com/pkiops/docs/repository.htm
ROOT_SHA1 = "f40042e2e5f7e8ef8189fed15519aece42c3bfa2"
ROOT_SHA256 = "5367f20c7ade0e2bca790915056d086b720c33c1fa2a2661acf787e3292e1270"
ROOT_PEM = """-----BEGIN CERTIFICATE-----
MIIFzDCCA7SgAwIBAgIQVJjS0dRbGZVIE3nIEcCHmTANBgkqhkiG9w0BAQwFADB3
MQswCQYDVQQGEwJVUzEeMBwGA1UEChMVTWljcm9zb2Z0IENvcnBvcmF0aW9uMUgw
RgYDVQQDEz9NaWNyb3NvZnQgSWRlbnRpdHkgVmVyaWZpY2F0aW9uIFJvb3QgQ2Vy
dGlmaWNhdGUgQXV0aG9yaXR5IDIwMjAwHhcNMjAwNDE2MTgzNjE2WhcNNDUwNDE2
MTg0NDQwWjB3MQswCQYDVQQGEwJVUzEeMBwGA1UEChMVTWljcm9zb2Z0IENvcnBv
cmF0aW9uMUgwRgYDVQQDEz9NaWNyb3NvZnQgSWRlbnRpdHkgVmVyaWZpY2F0aW9u
IFJvb3QgQ2VydGlmaWNhdGUgQXV0aG9yaXR5IDIwMjAwggIiMA0GCSqGSIb3DQEB
AQUAA4ICDwAwggIKAoICAQCzkSoHgwZn/Z6d4MfAt6TmQgR/D6bbX/vVWtdFoPt3
C/CA86ZtWk15U9ighoRXRSDHolT7x6K/isduNfOiFcQvTuNKhZZJDf++mdgU9rwn
B+5Cmyv1C5IG5P1pE2WokXLymITrgz0O5NdxEkghyw3t9kdJt5v5yccXtoRP/7is
mtdzZ0mF44a9N0DQJYbU3rXCbWJq1al4vC1vSfnlbBQU/RTH02UWN97LbrxeKY39
YpsVLNYF5rmJMjOjYsfX1lJnCMQu9FYrnguHzOyntKaq6wXNGVelOgsEJxyRZ54t
Yi0vHr7awCDLBBnKM/uJvpjicqByNb554ZyDb+RtF2+Q8z0AhnU4jtDgSZq729P4
MMrVV4hoTXLTv21/cdj9vQ2ukmRIt1tveSa1zZuVIYTR7w8yPXtXjPNFB0x84F4Y
DjV2i22eyzZ0qwX44HNdMlaUZ5clCsY1PZSX58FEi4D9wfj0dBnlMPYG+yFXPgYc
i2sVhidJe4KTylnodUfoPzj0x1N5oLa04lxR771fOMET5ngMlVouxUBZKMwPJMDs
ugl3I5k4prYc2se6ILbXN9h/N68I4ztx225zG32ZcrDkhjNZdLUWAHtQbcaGE9r9
xDmCPSQAmmDaupTABVEsNKxQmROHu7MFgLJNMAJcuCaDXbRjc++uI5VPYCi+N9Vb
pQIDAQABo1QwUjAOBgNVHQ8BAf8EBAMCAYYwDwYDVR0TAQH/BAUwAwEB/zAdBgNV
HQ4EFgQUyH7SaoUqG8oZmAQHJ89QEE9oqKIwEAYJKwYBBAGCNxUBBAMCAQAwDQYJ
KoZIhvcNAQEMBQADggIBAK9q3eYZ5y2UQxlOy+lQlWSlA5ECi+I2gDsVolLCFhm2
alpddEMw9Jv/YHQJsSEekBZtxSSPXGaIY/RPzH3yEkxAEIsBn9qpyK7ylRvPnQXr
ST50oGhb5VYsZRyCflPaVtlGF3mSRcQQNghSKRfLL6byftRpJIoej7BzDcwcSquy
qu2nkWMBZCKoMrh+MiizZ3MtkbTcMQEL90cKpvHXSu1WYMQsCKN7QLC8dCdSh9a+
iN03ioluZ4gd9cldoP62qzqA1xqXPBc2IkEerE3Vg+Y8OL1PMOlUqdO2BMMydmG7
sBjFKxizwIDVt5WwXlFNIvzsWKro2JS0pS7tkt7nGHwhV91VY/e/bc0f0qZ3KHDH
4ls6WwjSW07IAJaz4YM2r4YKZVx09ursemp0oPBL7u+Uo6xQ8oft1zowg8n7fVe+
5eP4QcrlZK6zo+xY7IWazO+56vNWGLlcc5qvxXcXg1nbNxoYclSlQdK2I3WjQ5rl
d3yWebdBjb/s3ICgn9F3dVhfNRPgJRpnC33OJfoHCuRhIdjUHOUHxjaZ9JbQxhX+
Ts3Xroud2xb9BMaSvdSI5qmjqrv3ZDg7X8wM0DW+dBkDpsWqTKJhNoI+HfMrvJdd
20t4Oy31O+9gI+j17AsjNpWvmGa/U9N7uGlKKpZmacSUxvRfbqyYeIiABlyisu2i
-----END CERTIFICATE-----
"""


class Failure(Exception):
    pass


def version_key(tag):
    if not re.match(r"v\d{1,9}(\.\d{1,9}){3}\Z", tag or ""):
        raise Failure(f"not a release tag (want vN.N.N.N): {tag!r}")
    return tuple(int(p) for p in tag[1:].split("."))


def expected_files(tag):
    """{name: size limit} of everything the checksum list must name, no more and no less."""
    files = {f"TDPdf-{tag}-win-x64.exe": 300 * MB, f"TDPdf-{tag[1:]}-src.zip": 200 * MB, NOTICES: 10 * MB}
    if version_key(tag) >= (3, 0, 0, 1):
        files[f"TDPdf-{tag}-sbom.cdx.json"] = 20 * MB
    return files


def parse_sums(text, tag):
    expected = expected_files(tag)
    listed = {}
    for line in text.lstrip("\ufeff").splitlines():
        if not line.strip():
            continue
        m = re.match(r"([0-9A-Fa-f]{64})[ \t]+\*?(\S+)[ \t]*\Z", line)
        if not m:
            raise Failure(f"{SUMS} has a line that is not a checksum: {line[:200]!r}")
        name = m.group(2)
        if name not in expected:  # an exact list, so no path, no "..", nothing extra
            raise Failure(f"{SUMS} names a file that is not part of {tag}: {name[:200]!r}")
        if name in listed:
            raise Failure(f"{SUMS} lists {name} twice")
        listed[name] = m.group(1).lower()
    missing = sorted(set(expected) - set(listed))
    if missing:
        raise Failure(f"{SUMS} lacks: {', '.join(missing)}")
    return listed


def pe_file_version(path):
    """The FileVersion in the exe's own version resource."""
    with open(path, "rb") as f:
        data = f.read()
    try:
        pe = struct.unpack_from("<I", data, 0x3C)[0]
        if data[:2] != b"MZ" or data[pe:pe + 4] != b"PE\0\0":
            raise Failure("the exe is not a Windows program")
        count = struct.unpack_from("<H", data, pe + 6)[0]
        table = pe + 24 + struct.unpack_from("<H", data, pe + 20)[0]
        for i in range(count):
            off = table + 40 * i
            if data[off:off + 8].rstrip(b"\0") == b".rsrc":
                va, raw_size, raw = struct.unpack_from("<III", data, off + 12)
                break
        else:
            raise Failure("the exe has no resources")

        def entries(where):
            named, numbered = struct.unpack_from("<HH", data, raw + where + 12)
            return [struct.unpack_from("<II", data, raw + where + 16 + 8 * i) for i in range(min(named + numbered, 64))]

        for kind, types in entries(0):
            if kind != 16:  # RT_VERSION
                continue
            for _, names in entries(types & 0x7FFFFFFF):
                for _, leaf in entries(names & 0x7FFFFFFF):
                    rva, size = struct.unpack_from("<II", data, raw + leaf)
                    blob = data[raw + rva - va:raw + rva - va + min(size, 65536)]
                    at = blob.find(struct.pack("<I", 0xFEEF04BD))
                    if at >= 0:
                        ms, ls = struct.unpack_from("<II", blob, at + 8)
                        return (ms >> 16, ms & 0xFFFF, ls >> 16, ls & 0xFFFF)
    except struct.error:
        raise Failure("the exe's headers are damaged") from None
    raise Failure("the exe has no version")


def check_signature_report(code, report):
    """Reads `osslsigncode verify` output: exactly one signature, verified, made by us."""
    if code != 0:
        raise Failure("osslsigncode rejects the signature:\n" + report[-3000:])
    if not re.search(r"^Number of verified signatures: 1\s*$", report, re.M):
        raise Failure("the exe must carry exactly one signature")
    subjects = re.findall(r"^Signer's certificate:\s*\n\s*-+\s*\n\s*Signer #0:\s*\n\s*Subject: (.*?)\s*$", report, re.M)
    ours = rf"/C=US/ST=Texas(/L=[^/]+)?/O={PUBLISHER}/CN={PUBLISHER}"
    if len(subjects) != 1 or not re.fullmatch(ours, subjects[0]):
        raise Failure(f"the exe is not signed by {PUBLISHER}: {subjects}")


def root_certificate(directory):
    import base64
    der = base64.b64decode("".join(line for line in ROOT_PEM.split() if not line.startswith(("-----", "CERTIFICATE"))))
    if hashlib.sha256(der).hexdigest() != ROOT_SHA256 or hashlib.sha1(der).hexdigest() != ROOT_SHA1:
        raise Failure("the pinned root certificate does not have the published fingerprint")
    path = os.path.join(directory, "microsoft-identity-root-2020.pem")
    with open(path, "w") as f:
        f.write(ROOT_PEM)
    return path


def verify_exe(path, tag, work, tool="osslsigncode"):
    root = root_certificate(work)
    # The same root for the timestamp: a signature whose certificate lived three days needs it.
    r = subprocess.run([tool, "verify", "-CAfile", root, "-TSA-CAfile", root, "-in", path],
                       capture_output=True, text=True, errors="replace", timeout=600,
                       env={"PATH": os.environ.get("PATH", "")})  # it parses a download: no token in its reach
    check_signature_report(r.returncode, r.stdout + r.stderr)
    if pe_file_version(path) != version_key(tag):
        raise Failure(f"the exe is version {pe_file_version(path)}, not {tag}")


def git_blob_sha(data):
    return hashlib.sha1(b"blob %d\0" % len(data) + data).hexdigest()


def verify_source_zip(path, tree):
    """Every entry is a file of the tag: {path: git blob sha}. A checkout may have turned LF into CRLF."""
    with zipfile.ZipFile(path) as z:
        entries = [e for e in z.infolist() if not e.is_dir()]
        if len(entries) > 20000 or sum(e.file_size for e in entries) > 1024 * MB:
            raise Failure("the source zip is implausibly large")
        seen = set()
        for e in entries:
            name = e.filename.replace("\\", "/")
            if name not in tree or name in seen:
                raise Failure(f"the source zip has a file the tag does not: {name[:200]!r}")
            seen.add(name)
            data = z.read(e)
            if tree[name] not in (git_blob_sha(data), git_blob_sha(data.replace(b"\r\n", b"\n"))):
                raise Failure(f"the source zip's {name} differs from the tag")
    for must in ("LICENSE", "TDPdf.csproj"):
        if must not in seen:
            raise Failure(f"the source zip lacks {must}")


# ── HTTP ─────────────────────────────────────────────────────────────────────


class DropAuthRedirect(urllib.request.HTTPRedirectHandler):
    """GitHub redirects asset downloads to another host, which must not get the token."""

    def redirect_request(self, req, *args, **kwargs):
        new = super().redirect_request(req, *args, **kwargs)
        if new is not None:
            new.remove_header("Authorization")
        return new


OPENER = urllib.request.build_opener(DropAuthRedirect)


def request(method, url, token=None, data=None, headers=None, limit=50 * MB, sink=None, timeout=900):
    """(status, body). With sink, the body is written there and (status, sha256) returned."""
    h = {"User-Agent": "tdpdf-public-release"}
    h.update(headers or {})
    if token:
        h["Authorization"] = f"Bearer {token}"
    try:
        with OPENER.open(urllib.request.Request(url, data=data, method=method, headers=h), timeout=timeout) as r:
            digest, chunks, total = hashlib.sha256(), [], 0
            while True:
                block = r.read(MB)
                if not block:
                    break
                total += len(block)
                if total > limit:
                    raise Failure(f"{url} is larger than {limit} bytes")
                digest.update(block)
                sink.write(block) if sink else chunks.append(block)
            return r.status, digest.hexdigest() if sink else b"".join(chunks)
    except urllib.error.HTTPError as e:
        return e.code, e.read(2000)
    except (urllib.error.URLError, TimeoutError, ConnectionError, OSError) as e:
        return 0, str(e).encode()


class GitHub:
    def __init__(self, repo, token, api=API):
        self.base, self.token = f"{api}/repos/{repo}", token

    def call(self, method, url, what, ok=(200, 201, 204), obj=None, data=None, headers=None):
        h = {"Accept": "application/vnd.github+json"}
        h.update(headers or {})
        if obj is not None:
            data = json.dumps(obj).encode()
        code, body = request(method, url if url.startswith("http") else self.base + url, self.token, data, h)
        if code not in ok:
            raise Failure(f"GitHub refused to {what} (HTTP {code}): {body[:500]!r}")
        return json.loads(body) if body else {}

    def releases(self):
        found = []
        for page in range(1, 51):
            batch = self.call("GET", f"/releases?per_page=100&page={page}", "list releases")
            if not batch:
                return found
            found += batch
        raise Failure("too many releases")

    def raw_file(self, path, ref):
        code, body = request("GET", f"{self.base}/contents/{urllib.parse.quote(path)}?ref={ref}", self.token,
                             headers={"Accept": "application/vnd.github.raw"})
        if code != 200:
            raise Failure(f"cannot read {path} at {ref} (HTTP {code})")
        return body

    def tree(self, sha):
        t = self.call("GET", f"/git/trees/{sha}?recursive=1", "read the tag's file list")
        if t.get("truncated"):
            raise Failure("GitHub truncated the tag's file list")
        return {e["path"]: e["sha"] for e in t["tree"] if e["type"] == "blob"}


# ── storage and publishing ───────────────────────────────────────────────────


def wait_for_sums(base, tag, budget=WAIT_SECONDS, sleep=time.sleep, clock=time.monotonic):
    """The tag reaches GitHub before Forgejo has signed and uploaded; SHA256SUMS.txt arrives last."""
    deadline, pause = clock() + budget, 60
    while True:
        code, body = request("GET", f"{base}/{tag}/{SUMS}", limit=65536, timeout=60)
        if code == 200:
            return body
        if clock() >= deadline:
            raise Failure(f"{base}/{tag}/{SUMS} did not appear within {budget // 60} minutes (last HTTP {code})")
        print(f"not there yet (HTTP {code}); looking again in {pause} s", flush=True)
        sleep(pause)
        pause = min(pause * 2, 300)


def fetch_files(base, tag, sums, directory):
    listed = parse_sums(sums.decode("utf-8", errors="replace"), tag)
    limits = expected_files(tag)
    files = {}
    for name, want in listed.items():
        files[name] = os.path.join(directory, name)
        with open(files[name], "wb") as f:
            code, got = request("GET", f"{base}/{tag}/{name}", limit=limits[name], sink=f)
        if code != 200:
            raise Failure(f"could not download {name} (HTTP {code})")
        if got != want:
            raise Failure(f"{name} does not match {SUMS}")
        print(f"downloaded {name}")
    files[SUMS] = os.path.join(directory, SUMS)
    with open(files[SUMS], "wb") as f:
        f.write(sums)
    return files


def already_public(releases, tag):
    """True when this tag has a published release with every file. A partial one is never overwritten."""
    live = [r for r in releases if r["tag_name"] == tag and not r["draft"]]
    if not live:
        return False
    names = {a["name"] for a in live[0]["assets"]}
    missing = sorted((set(expected_files(tag)) | {SUMS}) - names)
    if missing:
        raise Failure(f"a published release for {tag} exists without {', '.join(missing)}; it is not overwritten. "
                      "Delete it by hand if it is wrong, then run this again.")
    return True


def publish(gh, tag, files, notes):
    releases = gh.releases()
    if already_public(releases, tag):
        print(f"{tag} is already public; nothing to do.")
        return
    drafts = [r for r in releases if r["tag_name"] == tag and r["draft"]]
    body = {"tag_name": tag, "name": f"TDPdf {tag}", "body": notes, "draft": True, "prerelease": False}
    for extra in drafts[1:]:
        gh.call("DELETE", f"/releases/{extra['id']}", "delete a second leftover draft")
    if drafts:
        release = gh.call("PATCH", f"/releases/{drafts[0]['id']}", "reuse the draft", obj=body)
        for asset in release.get("assets") or []:
            gh.call("DELETE", f"/releases/assets/{asset['id']}", "delete a leftover file")
    else:
        release = gh.call("POST", "/releases", "create the draft release", obj=body)
    upload = release["upload_url"].split("{")[0]
    for name, path in files.items():  # SHA256SUMS.txt last
        with open(path, "rb") as f:
            gh.call("POST", f"{upload}?name={urllib.parse.quote(name)}", f"upload {name}", data=f.read(),
                    headers={"Content-Type": "application/octet-stream"})
        print(f"uploaded {name}")
    verify_uploaded(gh, release["id"], files)
    newer = [r for r in releases if not r["draft"] and not r["prerelease"]
             and re.match(r"v\d+(\.\d+){3}\Z", r["tag_name"]) and version_key(r["tag_name"]) > version_key(tag)]
    gh.call("PATCH", f"/releases/{release['id']}", "publish the release",
            obj={"draft": False, "make_latest": "false" if newer else "true"})
    print(f"published {tag}")


def verify_uploaded(gh, release_id, files):
    assets = gh.call("GET", f"/releases/{release_id}/assets?per_page=100", "read the files back")
    if sorted(a["name"] for a in assets) != sorted(files):
        raise Failure(f"the draft holds {sorted(a['name'] for a in assets)}, not {sorted(files)}")
    for a in assets:
        path = files[a["name"]]
        with open(path, "rb") as f:
            want = hashlib.sha256(f.read()).hexdigest()
        got = (a.get("digest") or "").removeprefix("sha256:")
        if not got:
            with tempfile.TemporaryFile() as sink:
                _, got = request("GET", a["url"], gh.token, headers={"Accept": "application/octet-stream"},
                                 limit=400 * MB, sink=sink)
        if a["size"] != os.path.getsize(path) or got != want:
            raise Failure(f"{a['name']} did not come back as uploaded")


def run(tag, sha, work, env=os.environ):
    version_key(tag)
    if not re.match(r"[0-9a-f]{40}\Z", sha or ""):
        raise Failure("--sha must be a full commit id")
    gh = GitHub(env["GITHUB_REPOSITORY"], env["GH_TOKEN"])
    if already_public(gh.releases(), tag):  # before the wait: an old tag may have nothing in storage
        print(f"{tag} is already public; nothing to do.")
        return
    notes = gh.raw_file(f".github/release-notes/{tag}.md", sha).decode("utf-8")
    sums = wait_for_sums(STORAGE, tag)
    files = fetch_files(STORAGE, tag, sums, work)
    verify_exe(files[f"TDPdf-{tag}-win-x64.exe"], tag, work)
    with open(files[NOTICES], "rb") as f:
        if f.read().replace(b"\r\n", b"\n") != gh.raw_file(NOTICES, sha).replace(b"\r\n", b"\n"):
            raise Failure(f"{NOTICES} is not the tag's own file")
    verify_source_zip(files[f"TDPdf-{tag[1:]}-src.zip"], gh.tree(sha))
    print("signature, version, notices and source zip verified")
    publish(gh, tag, files, notes)


# ── self-test (offline) ──────────────────────────────────────────────────────


def self_test():
    import contextlib
    import io
    passed = 0

    def ok(name, condition):
        nonlocal passed
        if not condition:
            print(f"FAIL {name}")
            sys.exit(1)
        passed += 1
        print(f"PASS {name}")

    def refused(fn, *args):
        try:
            with contextlib.redirect_stdout(io.StringIO()):
                fn(*args)
        except Failure as e:
            return str(e)
        return None

    tag = "v3.1.0.0"
    names = list(expected_files(tag))
    good = "".join(f"{'ab' * 32}  {n}\n" for n in names)
    ok("checksum list: the exact set is accepted", list(parse_sums(good, tag)) == names)
    ok("checksum list: an older tag has no SBOM", len(expected_files("v3.0.0.0")) == 3)
    for why, text in (
        ("an extra name", good + f"{'ab' * 32}  extra.exe\n"),
        ("a path", good.replace(NOTICES, "../" + NOTICES)),
        ("a duplicate", good + f"{'ab' * 32}  {names[0]}\n"),
        ("a missing file", "\n".join(good.splitlines()[1:])),
        ("an error page", "<html>503</html>"),
        ("a short hash", good.replace("ab" * 32, "ab" * 31, 1)),
        ("itself", good + f"{'ab' * 32}  {SUMS}\n"),
    ):
        ok(f"checksum list: {why} is refused", refused(parse_sums, text, tag) is not None)
    ok("tag: a shell string is refused", refused(version_key, "v1.2.3.4;rm") is not None)

    report = ("Signer's certificate:\n\t------------------\n\tSigner #0:\n"
              "\t\tSubject: /C=US/ST=Texas/L=Frisco/O=The Doodle Project/CN=The Doodle Project\n"
              "\t\tIssuer : /x\nSignature verification: ok\n\nNumber of verified signatures: 1\nSucceeded\n")
    ok("signature report: ours passes", refused(check_signature_report, 0, report) is None)
    ok("signature report: a failed exit is refused", refused(check_signature_report, 1, report) is not None)
    ok("signature report: another publisher is refused",
       refused(check_signature_report, 0, report.replace("CN=The Doodle Project", "CN=Evil")) is not None)
    ok("signature report: a lookalike publisher is refused",
       refused(check_signature_report, 0, report.replace("O=The Doodle Project/", "O=Evil/O=The Doodle Project/")) is not None)
    ok("signature report: two signatures are refused",
       refused(check_signature_report, 0, report.replace("signatures: 1", "signatures: 2")) is not None)

    work = tempfile.mkdtemp()
    ok("root certificate: matches the published fingerprints", os.path.getsize(root_certificate(work)) > 1000)
    exe = os.path.join(work, "not.exe")
    with open(exe, "wb") as f:
        f.write(b"MZ" + b"\0" * 10)
    ok("version: a damaged exe is refused", refused(pe_file_version, exe) is not None)

    tree = {"LICENSE": git_blob_sha(b"gpl\n"), "TDPdf.csproj": git_blob_sha(b"<a/>\n")}

    def zipped(entries):
        p = os.path.join(work, "src.zip")
        with zipfile.ZipFile(p, "w") as z:
            for n, d in entries.items():
                z.writestr(n, d)
        return p

    base = {"LICENSE": b"gpl\n", "TDPdf.csproj": b"<a/>\r\n"}
    ok("source zip: the tag's files pass, CRLF too", refused(verify_source_zip, zipped(base), tree) is None)
    ok("source zip: a changed file is refused",
       refused(verify_source_zip, zipped(dict(base, LICENSE=b"evil\n")), tree) is not None)
    ok("source zip: an added file is refused",
       refused(verify_source_zip, zipped(dict(base, **{"x.cs": b"x"})), tree) is not None)
    ok("source zip: an empty one is refused", refused(verify_source_zip, zipped({}), tree) is not None)

    ticks = iter(range(0, 10 ** 6, 100))
    ok("waiting: gives up after its budget",
       "did not appear" in (refused(wait_for_sums, "http://127.0.0.1:1", tag, 250, lambda s: None,
                                    lambda: next(ticks)) or ""))

    def rel(draft, have):
        return {"tag_name": tag, "draft": draft, "prerelease": False, "assets": [{"name": n} for n in have]}

    ok("existing release: none means go", already_public([], tag) is False)
    ok("existing release: a draft means go", already_public([rel(True, [])], tag) is False)
    ok("existing release: a complete one is left alone", already_public([rel(False, names + [SUMS])], tag) is True)
    ok("existing release: a partial one is an error, not an overwrite",
       refused(already_public, [rel(False, names)], tag) is not None)

    class FakeGitHub:
        def __init__(self, releases, corrupt=False):
            self.list, self.corrupt, self.assets, self.calls, self.token = releases, corrupt, [], [], "t"

        def releases(self):
            return self.list

        def call(self, method, url, what, obj=None, data=None, headers=None):
            self.calls.append((method, url, obj))
            if method == "POST" and url.startswith("https://up"):
                name = url.split("name=")[1]
                digest = hashlib.sha256(data + (b"?" if self.corrupt else b"")).hexdigest()
                self.assets.append({"id": len(self.assets), "name": name, "size": len(data), "digest": "sha256:" + digest})
            if method == "GET":
                return self.assets
            return {"id": 7, "upload_url": "https://up/assets{?name,label}", "assets": []}

    files = {}
    for n in names + [SUMS]:
        files[n] = os.path.join(work, n)
        with open(files[n], "wb") as f:
            f.write(n.encode())
    fake = FakeGitHub([dict(rel(False, []), tag_name="v3.0.0.1")])
    ok("publish: draft first, published last", refused(publish, fake, tag, files, "n") is None
       and fake.calls[0][2]["draft"] is True and fake.calls[-1][2] == {"draft": False, "make_latest": "true"})
    ok("publish: checksum list uploaded last", fake.assets[-1]["name"] == SUMS)
    fake = FakeGitHub([dict(rel(False, []), tag_name="v4.0.0.0")])
    refused(publish, fake, tag, files, "n")
    ok("publish: an older version does not become latest", fake.calls[-1][2]["make_latest"] == "false")
    fake = FakeGitHub([], corrupt=True)
    ok("publish: a damaged upload stays a draft", refused(publish, fake, tag, files, "n") is not None
       and not any(c[2] and c[2].get("draft") is False for c in fake.calls))
    print(f"ALL PASS ({passed} checks)")


def main(argv):
    if argv == ["--self-test"]:
        return self_test()
    p = argparse.ArgumentParser()
    p.add_argument("--tag", required=True)
    p.add_argument("--sha", required=True)
    p.add_argument("--work", required=True)
    a = p.parse_args(argv)
    run(a.tag, a.sha, a.work)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except Failure as e:
        print(f"::error::{e}", file=sys.stderr)
        sys.exit(1)
