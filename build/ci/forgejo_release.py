#!/usr/bin/env python3
"""
TDPdf releases live on Forgejo (private). This is everything CI does with them, standard library only.

    forgejo_release.py check    --tag v1.2.3.4                     may a tag push release this tag?
    forgejo_release.py stage    --tag T --sha SHA --notes F --dist D [--signed] [--dry-run]   fill the draft
    forgejo_release.py publish  --tag T --sha SHA --notes F --dist D [--signed]                publish it
    forgejo_release.py finish   --tag T                            publish the complete draft of a failed run
    forgejo_release.py download [--tag T] --dest D                 no --tag: the highest published version
    forgejo_release.py mirror   --tag T --dir D [--dry-run]        copy a release's files to Azure storage
    forgejo_release.py alarm                                       tell ntfy when the newest release is missing on GitHub
    forgejo_release.py --self-test

Environment: FORGEJO_SERVER (https://host), FORGEJO_REPO (owner/name), FORGEJO_TOKEN, and for mirror
AZURE_STORAGE_TOKEN, for alarm NTFY_URL. The token must be allowed to download release files, not only to use the API:
Forgejo serves the files from web routes, where an Actions job token may see nothing on a private repo.

A consumer must never see a half-filled release: a new one stays a draft until every file has been
read back, and SHA256SUMS.txt is always the last file to arrive, on Forgejo and in storage.
"""
import argparse
import datetime
import hashlib
import json
import os
import re
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

SUMS = "SHA256SUMS.txt"
TAG_RE = re.compile(r"v\d{1,9}(\.\d{1,9}){3}\Z")
NAME_RE = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,127}\Z")
BLOB_BASE = "https://tdpdfreleases.blob.core.windows.net/releases"
MAX_PAGES = 50
PUBLIC_FILES = "https://github.com/The-Doodle-Project/TDPdf/releases/download"
ALARM_AFTER = 4 * 3600
ALARM_MARKER = "<!-- public-release-alarm: sent -->"
CONTENT_TYPES = {
    ".exe": "application/vnd.microsoft.portable-executable",
    ".zip": "application/zip",
    ".json": "application/json",
    ".md": "text/markdown; charset=utf-8",
    ".txt": "text/plain; charset=utf-8",
}


class Failure(Exception):
    pass


def check_tag(tag):
    if not TAG_RE.match(tag or ""):
        raise Failure(f"not a release tag (want vN.N.N.N): {tag!r}")
    return tag


def version_key(tag):
    return tuple(int(p) for p in tag[1:].split("."))


def required_files(tag):
    """What tdpdf-fleet and the site insist on."""
    names = [f"TDPdf-{tag}-win-x64.exe", f"TDPdf-{tag[1:]}-src.zip", "THIRD-PARTY-NOTICES.md", SUMS]
    if version_key(tag) >= (3, 0, 0, 1):
        names.append(f"TDPdf-{tag}-sbom.cdx.json")
    return names


def parse_sums(text):
    listed = {}
    for line in text.lstrip("\ufeff").splitlines():
        if not line.strip():
            continue
        m = re.match(r"([0-9A-Fa-f]{64})[ \t]+\*?(\S+)[ \t]*\Z", line)
        if not m or not NAME_RE.match(m.group(2)) or m.group(2) == SUMS:
            raise Failure(f"{SUMS} has a line that is not a checksum of a release file: {line[:200]!r}")
        if m.group(2) in listed:
            raise Failure(f"{SUMS} lists {m.group(2)} twice")
        listed[m.group(2)] = m.group(1).lower()
    return listed


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def read_dist(tag, directory):
    """{name: path} of a complete set whose checksums match, SHA256SUMS.txt last."""
    names = sorted(os.listdir(directory))
    bad = [n for n in names if not NAME_RE.match(n) or not os.path.isfile(os.path.join(directory, n))]
    if bad:
        raise Failure(f"unexpected entries in {directory}: {bad}")
    missing = [n for n in required_files(tag) if n not in names]
    if missing:
        raise Failure(f"the release is incomplete, missing: {', '.join(missing)}")
    with open(os.path.join(directory, SUMS), encoding="utf-8") as f:
        listed = parse_sums(f.read())
    others = [n for n in names if n != SUMS]
    if sorted(listed) != others:
        raise Failure(f"{SUMS} does not list exactly the other files: {sorted(listed)} against {others}")
    for n in others:
        if sha256_file(os.path.join(directory, n)) != listed[n]:
            raise Failure(f"{n} does not match its line in {SUMS}")
    return {n: os.path.join(directory, n) for n in others + [SUMS]}


# ── HTTP ─────────────────────────────────────────────────────────────────────


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


OPENER = urllib.request.build_opener(NoRedirect)


def http(method, url, headers=None, data=None, timeout=600, follow=False):
    """(status, body). Never follows a redirect with our headers: the token stays on its own host."""
    attempts = 3 if method == "GET" else 1
    for attempt in range(1, attempts + 1):
        try:
            req = urllib.request.Request(url, data=data, method=method, headers=headers or {})
            with OPENER.open(req, timeout=timeout) as r:
                return r.status, r.read()
        except urllib.error.HTTPError as e:
            if follow and e.code in (301, 302, 303, 307, 308) and e.headers.get("Location"):
                target = urllib.parse.urljoin(url, e.headers["Location"])
                return http("GET", target, {}, timeout=timeout)
            if e.code < 500 or attempt == attempts:
                return e.code, e.read()
        except (urllib.error.URLError, TimeoutError, ConnectionError) as e:
            if attempt == attempts:
                raise Failure(f"{method} {url}: {e}") from None
        time.sleep(2 * attempt)


class Forgejo:
    def __init__(self, server, repo, token):
        if not token:
            raise Failure("FORGEJO_TOKEN is empty")
        self.server = server.rstrip("/")
        self.repo = repo
        self.api = f"{self.server}/api/v1/repos/{repo}"
        self.auth = {"Authorization": f"token {token}"}

    def refused(self, what, code, body):
        hint = ""
        if code in (401, 403, 404):
            hint = (" The token is not accepted or lacks a permission: set the repository secret named in the"
                    " workflow to a Forgejo token with write on this repository (read is enough to download).")
        return Failure(f"Forgejo refused to {what} (HTTP {code}): {body[:300].decode(errors='replace')}.{hint}")

    def call(self, method, path, what, ok=(200, 201, 204), data=None, content_type="application/json", missing_ok=False):
        headers = dict(self.auth)
        if data is not None:
            headers["Content-Type"] = content_type
        code, body = http(method, self.api + path, headers, data)
        if missing_ok and code == 404:
            return None
        if code not in ok:
            raise self.refused(what, code, body)
        return json.loads(body) if body else {}

    def send(self, method, path, what, obj):
        return self.call(method, path, what, data=json.dumps(obj).encode())

    def releases(self):
        found = []
        for page in range(1, MAX_PAGES + 1):
            batch = self.call("GET", f"/releases?limit=50&page={page}", "list releases")
            if not batch:
                return found
            found += batch
        raise Failure(f"more than {MAX_PAGES} pages of releases")

    def release(self, release_id):
        return self.call("GET", f"/releases/{release_id}", "read the release")

    def fetch(self, asset):
        code, body = http("GET", f"{self.server}/attachments/{asset['uuid']}", self.auth, follow=True)
        if code != 200:
            raise self.refused(f"download {asset['name']}", code, body)
        return body

    def upload(self, release_id, name, path):
        boundary = uuid.uuid4().hex
        with open(path, "rb") as f:
            content = f.read()
        head = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"attachment\"; filename=\"{name}\"\r\n"
                "Content-Type: application/octet-stream\r\n\r\n").encode()
        self.call("POST", f"/releases/{release_id}/assets?name={urllib.parse.quote(name)}", f"upload {name}",
                  data=head + content + f"\r\n--{boundary}--\r\n".encode(),
                  content_type=f"multipart/form-data; boundary={boundary}")

    def delete_asset(self, release_id, asset):
        self.call("DELETE", f"/releases/{release_id}/assets/{asset['id']}", f"delete {asset['name']}")

    def probe(self, releases):
        """Fails before anything is created when this token cannot download release files."""
        for r in releases:
            small = [a for a in r.get("assets") or [] if a["name"] == SUMS]
            if not r["draft"] and small:
                self.fetch(small[0])
                return r["tag_name"]
        return None


def published(releases):
    ok = [r for r in releases if not r["draft"] and not r["prerelease"] and TAG_RE.match(r["tag_name"])]
    return sorted(ok, key=lambda r: version_key(r["tag_name"]), reverse=True)


# ── commands ─────────────────────────────────────────────────────────────────


def check(fj, tag):
    """
    A tag push may release a tag that has no published release. A draft is a failed run's leftover, and so is
    a release without its checksum list: Forgejo publishes a leftover draft when its tag is pushed again.
    """
    fj.call("GET", "", "read the repository")  # a bad token also answers 404 below, so prove it first
    found = fj.call("GET", f"/releases/tags/{check_tag(tag)}", "look for an existing release", missing_ok=True)
    if found is not None and not found.get("draft") and any(a["name"] == SUMS for a in found.get("assets") or []):
        raise Failure(f"a release for {tag} already exists. Use workflow_dispatch to re-release a tag in place.")
    print(f"No published release for {tag} yet.")


def verify_assets(fj, release_id, files, names):
    assets = fj.release(release_id).get("assets") or []
    for name in names:
        hit = [a for a in assets if a["name"] == name]
        if len(hit) != 1 or hit[0]["size"] != os.path.getsize(files[name]):
            raise Failure(f"read-back: {name} is not on the release once with the right size")
        if hashlib.sha256(fj.fetch(hit[0])).hexdigest() != sha256_file(files[name]):
            raise Failure(f"read-back: {name} came back with different bytes")
    extra = [a["name"] for a in assets if a["name"] not in files]
    if extra:
        raise Failure(f"read-back: the release has files that are not part of it: {extra}")


def fill(fj, release_id, files):
    """Replaces the release's files; SHA256SUMS.txt goes first out and last in."""
    old = fj.release(release_id).get("assets") or []
    for asset in sorted(old, key=lambda a: a["name"] != SUMS):
        fj.delete_asset(release_id, asset)
    others = [n for n in files if n != SUMS]
    for name in others:
        fj.upload(release_id, name, files[name])
        print(f"uploaded {name}")
    verify_assets(fj, release_id, files, others)
    fj.upload(release_id, SUMS, files[SUMS])
    try:
        verify_assets(fj, release_id, files, [SUMS])
    except Failure:
        # Without its checksum list every consumer refuses the release.
        for asset in fj.release(release_id).get("assets") or []:
            if asset["name"] == SUMS:
                fj.delete_asset(release_id, asset)
        raise
    print(f"uploaded {SUMS}; every file read back with the same bytes")


def publish(fj, tag, sha, notes_file, dist, signed, dry_run, stage):
    """
    With stage, fills a draft that no consumer sees; the files then go to storage; without it, publishes that
    draft. A tag that is already published has no draft: its files are replaced in the second call.
    """
    check_tag(tag)
    files = read_dist(tag, dist)
    with open(notes_file, encoding="utf-8") as f:
        notes = f.read()
    repo = fj.call("GET", "", "read the repository")
    if not (repo.get("permissions") or {}).get("push"):
        raise Failure("the Forgejo token cannot write releases on this repository")
    releases = fj.releases()
    probed = fj.probe(releases)
    print(f"Token accepted; file download checked against {probed or 'nothing (no published release yet)'}.")
    mine = [r for r in releases if r["tag_name"] == tag]
    live = [r for r in mine if not r["draft"]]
    drafts = [r for r in mine if r["draft"]]
    if not signed and not dry_run:
        # tdpdf-fleet, the Store and the public release all refuse an unsigned exe, and a published
        # release without storage would stop the site's builds.
        raise Failure(f"{tag}: the exe is unsigned, so it is not released")
    if dry_run:
        state = "replace the files of the published release" if live else (
            "reuse the leftover draft" if drafts else "create a draft, fill it, then publish it")
        print(f"Dry run, nothing changed. Would {state} for {tag} with: {', '.join(files)}")
        return

    body = {"tag_name": tag, "target_commitish": sha, "name": f"TDPdf {tag}", "body": notes, "prerelease": False}
    if stage and live:
        print(f"{tag} is already published; its files are replaced in the publish step.")
        return
    if live:
        # A deliberate re-release. Meanwhile consumers see a release without SHA256SUMS.txt (or, between
        # two calls, without some file) and refuse it; tdpdf-fleet and the site try again later. They
        # never see new files under old checksums. A failed run leaves it that way until it is re-run.
        release_id = live[0]["id"]
        fill(fj, release_id, files)
        fj.send("PATCH", f"/releases/{release_id}", "update the release text",
                {"name": body["name"], "body": notes})
    elif stage:
        for extra in drafts[1:]:
            fj.call("DELETE", f"/releases/{extra['id']}", "delete a second leftover draft")
        if drafts:
            release_id = drafts[0]["id"]
            fj.send("PATCH", f"/releases/{release_id}", "reuse the draft", dict(body, draft=True))
        else:
            release_id = fj.send("POST", "/releases", "create the draft release", dict(body, draft=True))["id"]
        try:
            fill(fj, release_id, files)
        except Failure:
            # Pushing the tag again would publish a half-filled draft, so none is left behind.
            fj.call("DELETE", f"/releases/{release_id}", "delete the unfinished draft")
            raise
        print(f"The draft for {tag} is complete.")
        return
    else:
        if len(drafts) != 1:
            raise Failure(f"{tag} has {len(drafts)} drafts, not one; run the stage step first")
        release_id = drafts[0]["id"]
        verify_assets(fj, release_id, files, list(files))
        fj.send("PATCH", f"/releases/{release_id}", "publish the release", {"draft": False})
    if fj.release(release_id)["draft"]:
        raise Failure(f"the release for {tag} is still a draft after publishing it")
    print(f"Published {tag}: {fj.server}/{fj.repo}/releases/tag/{tag}")


def finish(fj, tag, base=BLOB_BASE):
    """
    Publishes the draft a run left behind after it had filled storage. GitHub publishes from storage alone, so
    signing the version again would put two different programs out under one number.
    """
    check_tag(tag)
    mine = [r for r in fj.releases() if r["tag_name"] == tag]
    if len(mine) != 1 or not mine[0]["draft"]:
        raise Failure(f"{tag} is not exactly one draft: nothing to finish")
    assets = {a["name"]: a for a in mine[0].get("assets") or []}
    if sorted(a["name"] for a in mine[0].get("assets") or []) != sorted(required_files(tag)):
        raise Failure(f"the draft for {tag} is not complete: {sorted(assets)}")
    sums = fj.fetch(assets[SUMS])
    code, public = http("GET", f"{base}/{tag}/{SUMS}")
    if code != 200 or public != sums:
        raise Failure(f"storage does not hold the files of this draft (HTTP {code}); run release.yml again instead")
    listed = parse_sums(sums.decode("utf-8"))
    if sorted(listed) != sorted(n for n in assets if n != SUMS):
        raise Failure(f"{SUMS} of the draft does not list exactly the other files")
    for name, want in listed.items():
        if hashlib.sha256(fj.fetch(assets[name])).hexdigest() != want:
            raise Failure(f"{name} of the draft does not match {SUMS}")
    fj.send("PATCH", f"/releases/{mine[0]['id']}", "publish the release", {"draft": False})
    if tag not in [r["tag_name"] for r in published(fj.releases())]:
        raise Failure(f"{tag} is still not published")
    print(f"Published {tag}, with the files storage already had.")


def download(fj, tag, dest):
    """The release's files, checked against its SHA256SUMS.txt. Returns the tag."""
    if tag:
        check_tag(tag)
        hits = [r for r in published(fj.releases()) if r["tag_name"] == tag]
    else:
        hits = published(fj.releases())[:1]  # by version: Forgejo's own "latest" goes by upload date
    if not hits:
        raise Failure(f"Forgejo has no published release {tag or ''}".rstrip())
    release, tag = hits[0], hits[0]["tag_name"]
    assets = release.get("assets") or []
    by_name = {a["name"]: a for a in assets}
    if len(by_name) != len(assets) or any(not NAME_RE.match(n) for n in by_name):
        raise Failure(f"release {tag} has duplicate or odd file names")
    missing = [n for n in required_files(tag) if n not in by_name]
    if missing:
        raise Failure(f"release {tag} is incomplete, missing: {', '.join(missing)}")
    sums = fj.fetch(by_name[SUMS])
    listed = parse_sums(sums.decode("utf-8"))
    if sorted(listed) != sorted(n for n in by_name if n != SUMS):
        raise Failure(f"{SUMS} of {tag} does not list exactly the other files")
    os.makedirs(dest, exist_ok=True)
    for name, want in listed.items():
        data = fj.fetch(by_name[name])
        if hashlib.sha256(data).hexdigest() != want:
            raise Failure(f"{name} of {tag} does not match {SUMS}")
        with open(os.path.join(dest, name), "wb") as f:
            f.write(data)
    with open(os.path.join(dest, SUMS), "wb") as f:
        f.write(sums)
    print(f"Downloaded and verified {tag}: {', '.join(sorted(by_name))}")
    return tag


def mirror(tag, directory, token, base=BLOB_BASE, dry_run=False):
    """All files of a release into public-read blob storage. SHA256SUMS.txt there means the set is complete."""
    files = read_dist(check_tag(tag), directory)
    urls = {n: f"{base}/{tag}/{n}" for n in files}
    if dry_run:
        for name in files:
            print(f"Dry run, nothing changed. Would upload {urls[name]}")
        return
    if not token:
        raise Failure("AZURE_STORAGE_TOKEN is empty")
    auth = {"Authorization": f"Bearer {token}", "x-ms-version": "2023-11-03"}
    with open(files[SUMS], "rb") as f:
        new_sums = f.read()

    def drop_sums():
        code, body = http("DELETE", urls[SUMS], auth)
        if code not in (202, 404):
            raise Failure(f"could not delete {urls[SUMS]} (HTTP {code}): {body[:300]!r}")

    code, old_sums = http("GET", urls[SUMS])
    if code == 200 and old_sums != new_sums:
        drop_sums()  # the set is about to change, so it is not complete any more
    elif code not in (200, 404):
        raise Failure(f"could not read {urls[SUMS]} (HTTP {code})")
    for name, path in files.items():
        with open(path, "rb") as f:
            data = f.read()
        headers = dict(auth, **{
            "x-ms-blob-type": "BlockBlob",
            "x-ms-blob-content-type": CONTENT_TYPES.get(os.path.splitext(name)[1], "application/octet-stream"),
            "Content-Type": "application/octet-stream",
        })
        code, body = http("PUT", urls[name], headers, data)
        if code != 201:
            raise Failure(f"upload of {name} to storage failed (HTTP {code}): {body[:300]!r}")
        code, got = http("GET", urls[name])  # no redirect is followed: the Store refuses one
        if code != 200 or got != data:
            if name == SUMS:
                drop_sums()
            raise Failure(f"{urls[name]} did not come back as uploaded (HTTP {code})")
        print(f"mirrored {urls[name]}")


def public_state(tag, base=PUBLIC_FILES):
    """
    'present', 'missing' or 'unknown'. Asks for the download links as a visitor does (GitHub answers with a
    redirect to a file that exists), not the API, whose limit per address this network often uses up.
    """
    try:
        codes = {http("GET", f"{base}/{tag}/{name}", {"User-Agent": "tdpdf-alarm"}, timeout=30)[0]
                 for name in (SUMS, f"TDPdf-{tag}-win-x64.exe")}
    except Failure:
        return "unknown"
    if 404 in codes:
        return "missing"
    return "present" if codes <= {200, 302} else "unknown"


def alarm(fj, ntfy_url, now=None, base=PUBLIC_FILES):
    """One ntfy message when the newest release is not public in time, remembered in the release's text."""
    newest = published(fj.releases())[:1]
    if not newest:
        print("Forgejo has no published release.")
        return
    release, tag = newest[0], newest[0]["tag_name"]
    stamp = release.get("published_at") or release.get("created_at") or ""
    age = (now or time.time()) - datetime.datetime.fromisoformat(stamp.replace("Z", "+00:00")).timestamp()
    if ALARM_MARKER in (release.get("body") or ""):
        print(f"{tag}: the alarm already went out.")
        return
    if age < ALARM_AFTER:
        print(f"{tag}: published {int(age // 60)} minutes ago, not due yet.")
        return
    state = public_state(tag, base)
    print(f"{tag} on GitHub: {state}")
    if state != "missing":
        return
    if not ntfy_url:
        raise Failure(f"{tag} is not public on GitHub, and NTFY_URL is not set")
    text = (f"TDPdf {tag} was released {int(age // 3600)} hours ago but is not on GitHub. "
            "See the public-release workflow run there.")
    try:
        code, _ = http("POST", ntfy_url, {"Title": f"TDPdf {tag} is not public on GitHub", "Priority": "high"},
                       text.encode(), timeout=20)
    except Exception:  # whatever it is: its text can hold the address, which is a secret
        code = 0
    if not 200 <= code < 300:
        raise Failure(f"{tag} is not public on GitHub, and ntfy did not take the alarm (HTTP {code})")
    body = (release.get("body") or "").rstrip()
    fj.send("PATCH", f"/releases/{release['id']}", "mark the release", {"body": f"{body}\n\n{ALARM_MARKER}\n"})


def output(**values):
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as f:
            f.writelines(f"{k}={v}\n" for k, v in values.items())


def main(argv):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("command", choices=["check", "stage", "publish", "finish", "download", "mirror", "alarm"])
    p.add_argument("--tag", default="")
    p.add_argument("--sha")
    p.add_argument("--notes")
    p.add_argument("--dist")
    p.add_argument("--dir")
    p.add_argument("--dest")
    p.add_argument("--signed", action="store_true")
    p.add_argument("--dry-run", action="store_true")
    a = p.parse_args(argv)
    env = os.environ.get
    if a.command == "mirror":
        mirror(a.tag, a.dir, env("AZURE_STORAGE_TOKEN", ""), dry_run=a.dry_run)
        return
    fj = Forgejo(env("FORGEJO_SERVER", ""), env("FORGEJO_REPO", ""), env("FORGEJO_TOKEN", ""))
    if a.command == "check":
        check(fj, a.tag)
    elif a.command in ("stage", "publish"):
        publish(fj, a.tag, a.sha, a.notes, a.dist, a.signed, a.dry_run, a.command == "stage")
    elif a.command == "finish":
        finish(fj, a.tag)
    elif a.command == "alarm":
        alarm(fj, env("NTFY_URL", ""))
    else:
        output(tag=download(fj, a.tag, a.dest))


# ── self-test: a fake Forgejo and a fake blob store on a local port ──────────


def self_test():
    import contextlib
    import http.server
    import io
    import threading

    state = {}

    def reset():
        state.clear()
        state.update(releases=[], blobs={}, next=100, log=[], fail_upload=None, corrupt=None,
                     push=True, token="good", job_token_web=True, public={}, ntfy=200, posted=[])

    def new_id():
        state["next"] += 1
        return state["next"]

    class Fake(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def reply(self, code, obj=None, raw=None, headers=()):
            body = raw if raw is not None else (json.dumps(obj).encode() if obj is not None else b"")
            self.send_response(code)
            for k, v in headers:
                self.send_header(k, v)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def handle_any(self, method):
            url = urllib.parse.urlsplit(self.path)
            query = urllib.parse.parse_qs(url.query)
            body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
            path = url.path
            state["log"].append(f"{method} {path}")
            if path.startswith("/blob/"):
                return self.blob(method, path, body)
            if path.startswith("/public/"):
                if self.headers.get("Authorization"):
                    return self.reply(400)  # the alarm must look as a stranger does
                return self.reply(state["public"].get(path.rsplit("/", 1)[1], 404))
            if path == "/ntfy":
                state["posted"].append((self.headers.get("Title"), body.decode()))
                return self.reply(state["ntfy"])
            if self.headers.get("Authorization") != f"token {state['token']}":
                return self.reply(401, {"message": "bad token"})
            assets = [a for r in state["releases"] for a in r["assets"]]
            if path.startswith("/attachments/"):
                if not state["job_token_web"]:
                    return self.reply(404)
                hit = [a for a in assets if a["uuid"] == path.split("/")[2]]
                if not hit:
                    return self.reply(404)
                data = hit[0]["data"]
                if state["corrupt"] == hit[0]["name"]:
                    data = data[:-1] + b"?"
                return self.reply(200, raw=data)
            prefix = "/api/v1/repos/o/r"
            if not path.startswith(prefix):
                return self.reply(404)
            parts = [x for x in path[len(prefix):].split("/") if x]

            def view(r):
                return dict(r, assets=[{k: v for k, v in a.items() if k != "data"} for a in r["assets"]])

            if not parts:
                return self.reply(200, {"permissions": {"push": state["push"]}})
            if parts == ["releases"] and method == "GET":
                page = int(query.get("page", ["1"])[0])
                batch = state["releases"][(page - 1) * 2:page * 2]  # small pages: pagination is exercised
                return self.reply(200, [view(r) for r in batch])
            if parts == ["releases"] and method == "POST":
                r = dict(json.loads(body), id=new_id(), assets=[])
                state["releases"].append(r)
                return self.reply(201, view(r))
            if parts[:2] == ["releases", "tags"]:
                hit = [r for r in state["releases"] if r["tag_name"] == parts[2] and not r["draft"]]
                return self.reply(200, view(hit[0])) if hit else self.reply(404, {})
            r = next((r for r in state["releases"] if str(r["id"]) == parts[1]), None)
            if r is None:
                return self.reply(404, {})
            if len(parts) == 2:
                if method == "PATCH":
                    r.update(json.loads(body))
                if method == "DELETE":
                    state["releases"].remove(r)
                    return self.reply(204)
                return self.reply(200, view(r))
            if method == "POST":
                name = query["name"][0]
                if state["fail_upload"] == name:
                    return self.reply(500, {"message": "disk full"})
                data = body.split(b"\r\n\r\n", 1)[1].rsplit(b"\r\n--", 1)[0]
                i = new_id()
                r["assets"].append({"id": i, "uuid": f"u{i}", "name": name, "size": len(data), "data": data})
                return self.reply(201, {})
            r["assets"] = [a for a in r["assets"] if str(a["id"]) != parts[3]]
            return self.reply(204)

        def blob(self, method, path, body):
            if method == "GET":
                if path not in state["blobs"]:
                    return self.reply(404)
                data = state["blobs"][path]
                if state["corrupt"] == path.rsplit("/", 1)[1]:
                    data += b"?"
                return self.reply(200, raw=data)
            if self.headers.get("Authorization") != "Bearer az":
                return self.reply(403)
            if method == "DELETE":
                return self.reply(202 if state["blobs"].pop(path, None) is not None else 404)
            if state["fail_upload"] == path.rsplit("/", 1)[1]:
                return self.reply(503)
            state["blobs"][path] = body
            return self.reply(201)

        do_GET = lambda self: self.handle_any("GET")
        do_POST = lambda self: self.handle_any("POST")
        do_PATCH = lambda self: self.handle_any("PATCH")
        do_PUT = lambda self: self.handle_any("PUT")
        do_DELETE = lambda self: self.handle_any("DELETE")

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Fake)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    base = f"http://127.0.0.1:{server.server_address[1]}"
    work = tempfile.mkdtemp()
    tag = "v3.1.0.0"
    passed = 0

    def ok(name, condition):
        nonlocal passed
        if not condition:
            print(f"FAIL {name}")
            sys.exit(1)
        passed += 1
        print(f"PASS {name}")

    def make_dist(where, tag=tag, salt=b"a"):
        d = os.path.join(work, where)
        os.makedirs(d, exist_ok=True)
        lines = []
        for n in required_files(tag):
            if n == SUMS:
                continue
            with open(os.path.join(d, n), "wb") as f:
                f.write(n.encode() + salt * 100)
            lines.append(f"{sha256_file(os.path.join(d, n))}  {n}\n")
        with open(os.path.join(d, SUMS), "w") as f:
            f.write("".join(lines))
        return d

    notes = os.path.join(work, "notes.md")
    with open(notes, "w") as f:
        f.write("Notes.\n")

    def quietly(fn, *args, **kwargs):
        """None on success, the failure's text otherwise."""
        try:
            with contextlib.redirect_stdout(io.StringIO()):
                fn(*args, **kwargs)
        except Failure as e:
            return str(e)
        return None

    def run(dist, signed=True, dry=False, t=tag):
        args = (Forgejo(base, "o/r", "good"), t, "abc", notes, dist, signed, dry)
        failed = quietly(publish, *args, True)
        return failed if failed or dry else quietly(publish, *args, False)

    def only():
        return state["releases"][-1]

    def names(r):
        return sorted(a["name"] for a in r["assets"])

    try:
        dist = make_dist("one")
        complete = sorted(required_files(tag))

        reset()
        ok("fresh release: publishes", run(dist) is None)
        ok("fresh release: not a draft, all files", not only()["draft"] and names(only()) == complete)
        uploads = [a["name"] for a in only()["assets"]]
        ok("fresh release: checksum list uploaded last", uploads[-1] == SUMS)
        ok("fresh release: title, notes, target", (only()["name"], only()["body"], only()["target_commitish"])
           == (f"TDPdf {tag}", "Notes.\n", "abc"))

        reset()
        state["releases"].append({"id": 1, "tag_name": "v1.0.0.0", "draft": False, "prerelease": False, "assets": []})
        state["releases"].append({"id": 2, "tag_name": "v1.0.0.1", "draft": False, "prerelease": False, "assets": []})
        for i in (3, 4):
            state["releases"].append({"id": i, "tag_name": tag, "draft": True, "prerelease": False, "assets": [
                {"id": i * 10, "uuid": f"old{i}", "name": "stale.bin", "size": 1, "data": b"x"}]})
        ok("leftover draft on a later page: publishes", run(dist) is None)
        mine = [r for r in state["releases"] if r["tag_name"] == tag]
        ok("leftover draft: one release, reused, stale file gone",
           len(mine) == 1 and mine[0]["id"] == 3 and not mine[0]["draft"] and names(mine[0]) == complete)

        newer = make_dist("two", salt=b"b")
        state["log"].clear()
        ok("already published: a re-release replaces it", run(newer) is None)
        replaced = [r for r in state["releases"] if r["tag_name"] == tag][0]
        ok("already published: new bytes, same release",
           replaced["id"] == 3 and not replaced["draft"] and [a["name"] for a in replaced["assets"]][-1] == SUMS
           and replaced["assets"][0]["data"].endswith(b"b"))
        deletes = [x for x in state["log"] if x.startswith("DELETE")]
        ok("already published: the checksum list is removed first", deletes[0].endswith(f"/{replaced_sums_id(deletes)}"))
        ok("already published: an unsigned build may not replace it", "unsigned" in (run(newer, signed=False) or ""))
        reset()
        ok("an unsigned build creates nothing", "unsigned" in (run(dist, signed=False) or "") and not state["releases"])
        ok("an unsigned build can be rehearsed", run(dist, signed=False, dry=True) is None and not state["releases"])
        reset()
        run(newer)
        ok("tag push check: refuses a published release",
           "already exists" in (quietly(check, Forgejo(base, "o/r", "good"), tag) or ""))

        reset()
        ok("tag push check: no release is a go", quietly(check, Forgejo(base, "o/r", "good"), tag) is None)
        state["releases"].append({"id": 1, "tag_name": tag, "draft": True, "prerelease": False, "assets": []})
        ok("tag push check: a leftover draft is a go", quietly(check, Forgejo(base, "o/r", "good"), tag) is None)
        state["releases"][0]["draft"] = False
        ok("tag push check: a leftover that Forgejo published is a go", quietly(check, Forgejo(base, "o/r", "good"), tag) is None)
        ok("a leftover that Forgejo published is completed", run(dist) is None and names(only()) == complete)
        ok("tag push check: a bad token is not a go",
           "HTTP 401" in (quietly(check, Forgejo(base, "o/r", "bad"), tag) or ""))

        reset()
        fj = Forgejo(base, "o/r", "good")
        ok("publish without a draft: refused", "0 drafts" in (quietly(publish, fj, tag, "abc", notes, dist, True, False, False) or ""))
        ok("stage: succeeds", quietly(publish, fj, tag, "abc", notes, dist, True, False, True) is None)
        ok("stage: complete, and still a draft", only()["draft"] and names(only()) == complete)
        only()["assets"][0]["data"] = b"swapped"
        ok("a draft changed after the stage step is not published",
           "read-back" in (quietly(publish, fj, tag, "abc", notes, dist, True, False, False) or "") and only()["draft"])

        reset()
        state["fail_upload"] = required_files(tag)[2]
        ok("upload fails halfway: the run fails", "HTTP 500" in (run(dist) or ""))
        ok("upload fails halfway: no draft is left behind", not state["releases"])
        state["fail_upload"] = None
        ok("upload fails halfway: the retry publishes", run(dist) is None and not only()["draft"]
           and len(state["releases"]) == 1)

        for victim in (required_files(tag)[0], SUMS):
            reset()
            state["corrupt"] = victim
            ok(f"corrupted read-back of {victim}: the run fails", "different bytes" in (run(dist) or ""))
            ok(f"corrupted read-back of {victim}: no draft is left behind", not state["releases"])

        reset()
        state["releases"].append({"id": 1, "tag_name": "v3.0.0.0", "draft": False, "prerelease": False, "assets": [
            {"id": 9, "uuid": "u9", "name": SUMS, "size": 1, "data": b"x"}]})
        state["job_token_web"] = False
        ok("token that cannot download: fails before creating anything",
           "download" in (run(dist) or "") and len(state["releases"]) == 1)
        state["job_token_web"] = True
        state["push"] = False
        ok("token that cannot write: fails", "cannot write" in (run(dist) or ""))
        state["push"] = True
        state["log"].clear()
        ok("dry run: succeeds", run(dist, dry=True) is None)
        ok("dry run: only reads", all(x.startswith("GET") for x in state["log"]) and len(state["releases"]) == 1)

        reset()
        short = make_dist("short")
        os.remove(os.path.join(short, f"TDPdf-{tag[1:]}-src.zip"))
        ok("incomplete dist: refused", "missing" in (run(short) or "") and not state["releases"])
        wrong = make_dist("wrong")
        with open(os.path.join(wrong, "THIRD-PARTY-NOTICES.md"), "ab") as f:
            f.write(b"!")
        ok("dist that does not match its checksums: refused", "match" in (run(wrong) or ""))

        for bad in ("0" * 64 + "  ../x", "0" * 63 + "  a", "0" * 64 + "  a\n" + "1" * 64 + "  a",
                    "<html>", "0" * 64 + "  " + SUMS):
            try:
                parse_sums(bad)
                ok(f"checksum list refused: {bad[:20]!r}", False)
            except Failure:
                ok(f"checksum list refused: {bad[-20:]!r}", True)

        reset()
        for t in ("v3.0.0.9", "v3.0.0.10", "v3.0.0.2"):
            run(make_dist(t, tag=t), t=t)
        state["releases"].append(dict(state["releases"][0], id=999, tag_name="v9.0.0.0", draft=True))
        dest = os.path.join(work, "down")
        fj = Forgejo(base, "o/r", "good")
        got = {}
        ok("download latest: highest version, not newest upload, no drafts",
           quietly(lambda: got.update(tag=download(fj, "", dest))) is None and got["tag"] == "v3.0.0.10")
        ok("download latest: every file there", sorted(os.listdir(dest)) == sorted(required_files("v3.0.0.10")))
        state["corrupt"] = "TDPdf-v3.0.0.2-win-x64.exe"
        ok("download: a file that does not match is refused",
           "does not match" in (quietly(download, fj, "v3.0.0.2", os.path.join(work, "bad")) or ""))
        ok("download: a draft is not a release",
           "no published release" in (quietly(download, fj, "v9.0.0.0", dest) or ""))

        reset()
        state["releases"].append({"id": 1, "tag_name": tag, "draft": False, "prerelease": False, "assets": [],
                                  "body": "Notes.", "published_at": "2026-01-01T00:00:00Z"})
        fj = Forgejo(base, "o/r", "good")
        published_at = 1767225600  # that stamp
        public = f"{base}/public"

        def look(hours, url=f"{base}/ntfy"):
            """(failure text or None, messages sent by this call)"""
            before = len(state["posted"])
            return quietly(alarm, fj, url, published_at + hours * 3600, public), len(state["posted"]) - before

        exe = f"TDPdf-{tag}-win-x64.exe"
        ok("alarm: not before four hours", look(3.9) == (None, 0))
        for code in (403, 429, 500):
            state["public"] = {SUMS: code, exe: code}
            ok(f"alarm: HTTP {code} from GitHub is unknown, not missing", look(5) == (None, 0))
        state["public"] = {SUMS: 302, exe: 302}
        ok("alarm: quiet when GitHub has the release", look(5) == (None, 0))
        state["public"] = {SUMS: 302}
        state["ntfy"] = 500
        failed, _ = look(5)
        ok("alarm: a message that was not taken fails the run and is not marked as sent",
           "ntfy" in (failed or "") and "/ntfy" not in failed and ALARM_MARKER not in state["releases"][0]["body"])
        failed, _ = look(5, f"{base}/nt fy-secret")
        ok("alarm: a malformed address fails without being shown", "ntfy did not take" in (failed or "") and "secret" not in failed)
        state["ntfy"] = 200
        ok("alarm: a release without the exe is missing", look(5) == (None, 1) and tag in state["posted"][-1][0])
        ok("alarm: once per release", look(50) == (None, 0) and state["releases"][0]["body"].startswith("Notes."))

        reset()
        blob = f"{base}/blob"
        key = f"/blob/{tag}/"
        ok("mirror: succeeds", quietly(mirror, tag, dist, "az", blob) is None)
        ok("mirror: every file, checksum list last",
           sorted(state["blobs"]) == sorted(key + n for n in required_files(tag))
           and list(state["blobs"])[-1] == key + SUMS)
        state["log"].clear()
        state["fail_upload"] = "THIRD-PARTY-NOTICES.md"
        ok("mirror of new files fails halfway: the run fails", "HTTP 503" in (quietly(mirror, tag, newer, "az", blob) or ""))
        ok("mirror of new files fails halfway: the old checksum list is gone", key + SUMS not in state["blobs"])
        reset()
        state["corrupt"] = f"TDPdf-{tag}-win-x64.exe"
        ok("mirror read-back differs: fails, no checksum list",
           "did not come back" in (quietly(mirror, tag, dist, "az", blob) or "") and key + SUMS not in state["blobs"])
        reset()
        fj = Forgejo(base, "o/r", "good")
        quietly(publish, fj, tag, "abc", notes, dist, True, False, True)
        ok("finish: refused while storage lacks the files", "storage" in (quietly(finish, fj, tag, blob) or "") and only()["draft"])
        quietly(mirror, tag, newer, "az", blob)
        ok("finish: refused when storage holds other files", "storage" in (quietly(finish, fj, tag, blob) or "") and only()["draft"])
        quietly(mirror, tag, dist, "az", blob)
        ok("finish: publishes the draft that storage holds", quietly(finish, fj, tag, blob) is None and not only()["draft"])
        ok("finish: refused once published", "nothing to finish" in (quietly(finish, fj, tag, blob) or ""))
        reset()
        ok("mirror dry run: no request at all",
           quietly(mirror, tag, dist, "az", blob, True) is None and not state["log"])
    finally:
        server.shutdown()
    print(f"ALL PASS ({passed} checks)")


def replaced_sums_id(deletes):
    # The checksum list had the highest asset id of the set it belonged to (it was uploaded last).
    return max(int(x.rsplit("/", 1)[1]) for x in deletes)


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]:
        self_test()
    else:
        try:
            main(sys.argv[1:])
        except Failure as e:
            print(f"::error::{e}", file=sys.stderr)
            sys.exit(1)
