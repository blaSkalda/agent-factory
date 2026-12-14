#!/usr/bin/env python3
"""Offline Git checks for Agent Factory. Only setup/install download a tool."""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import platform
import re
import shlex
import shutil
import struct
import subprocess
import sys
import tarfile
import tempfile
import urllib.request
import zipfile

PUBLIC_ROOT = "62bc0bd38feff65bddae9772ac441a39917f25df"
VERSION = "8.30.1"
ARCHIVES = {
    "darwin_arm64": "b40ab0ae55c505963e365f271a8d3846efbc170aa17f2607f13df610a9aeb6a5",
    "darwin_x64": "dfe101a4db2255fc85120ac7f3d25e4342c3c20cf749f2c20a18081af1952709",
    "linux_arm64": "e4a487ee7ccd7d3a7f7ec08657610aa3606637dab924210b3aee62570fb4b080",
    "linux_x64": "551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb",
    "windows_arm64": "b95f5e4f5c425cedca7ee203d9afd29597e692c4924a12ed42f970537c72cc0f",
    "windows_x64": "d29144deff3a68aa93ced33dddf84b7fdc26070add4aa0f4513094c8332afc4e",
}
HOOKS = ("pre-commit", "commit-msg", "pre-push")
MARKER = "# Agent Factory privacy hook"
IMAGES = {  # Reviewed icons. New binary content needs explicit review.
    "7d3f121b9ef08a393d11f899dca4e222007341d4",
    "f4744c470a91197232db1fab7189741105b42df8",
}
# Only the five already published lines in these old Git objects. This never
# suppresses credential, address, path or identity checks, or staged changes.
OLD_CONTEXT = {
    "CLAUDE.md": {"be8ff9c3b969", "be4a591384bf", "6a125bf32dbd", "57bf972c3abc", "d996956a0996"},
    "dokumentace/stav.md": {"eb6f19251190", "1214652a5bbd"},
    "tests/AgentFactory.Core.Tests/GrokTests.cs": {"4d897b2c7782"},
}
EMAIL = re.compile(r"[\w.%+'-]{1,64}@(?:[\w-]+\.)+[a-z]{2,}\b", re.I)
PUBLIC_EMAIL = re.compile(r"(?:[a-z0-9+._-]+@users\.noreply\.github\.com|noreply@github\.com)", re.I)
PATH_BLOCK = re.compile(
    r"(^|/)(?:\.env(?:\..*)?|\.aws|\.ssh|\.claude|\.codex|\.agent-factory|security-reports|"
    r"agy-code-review\.md|\.npmrc|\.netrc|id_(?:rsa|ed25519)|credentials(?:\.json)?|"
    r".*\.(?:pfx|p12|p8|pem|key|kdbx|sqlite3?|db|log|jsonl|dmp|bak|zip|7z|tar|gz|msi|dmg))($|/)", re.I)
PERSONAL = {
    "home-directory": re.compile(r"(?:[a-z]:)?[\\/]+(?:users|home)[\\/]+(?!me\b|a\b|o'neil\b)[\w.-]+", re.I),
    "telephone": re.compile(r"(?<!\w)\+(?:420|421)(?:[ -]?\d){9}(?!\d)"),
    "personal-number": re.compile(r"(?<!\d)\d{6}/\d{3,4}(?!\d)"),
    "bank-account": re.compile(r"\b(?:CZ|SK)(?:[ ]?\d){22}\b", re.I),
    "credential-url": re.compile(r"\b[a-z][a-z0-9+.-]*://[^\s/:@]+:[^\s/@]+@", re.I),
}
CONTEXT = re.compile(r"""owner\s+pays for|owner['’]s antivirus|billing (?:účet|account)\s+["'„\w]|"""
                     r"""["']session_id["']\s*:\s*["'](?!00000000-)[a-f0-9-]{32,}""", re.I)


class Blocked(Exception):
    pass


def git(*args, data=b""):
    return subprocess.run(["git", "--no-replace-objects", *args], input=data, capture_output=True,
                          check=True).stdout


def common():
    return Path(os.fsdecode(git("rev-parse", "--git-common-dir").strip())).resolve()


def scanner():
    return common() / "privacy" / VERSION / ("gitleaks.exe" if os.name == "nt" else "gitleaks")


def setup(archive, install):
    machine = platform.machine().lower()
    arch = {"aarch64": "arm64", "amd64": "x64", "x86_64": "x64"}.get(machine, machine)
    target = platform.system().lower() + "_" + arch
    if target not in ARCHIVES:
        raise Blocked("Unsupported Gitleaks platform.")
    binary = scanner()
    extension = "zip" if os.name == "nt" else "tar.gz"
    filename = f"gitleaks_{VERSION}_{target}.{extension}"
    if archive:
        raw = Path(archive).read_bytes()
    else:
        url = f"https://github.com/gitleaks/gitleaks/releases/download/v{VERSION}/{filename}"
        with urllib.request.urlopen(url, timeout=60) as response:
            raw = response.read(64 * 1024 * 1024)
    if hashlib.sha256(raw).hexdigest() != ARCHIVES[target]:
        raise Blocked("Gitleaks archive checksum mismatch.")
    if extension == "zip":
        with zipfile.ZipFile(io.BytesIO(raw)) as z:
            exe = z.read(binary.name)
    else:
        with tarfile.open(fileobj=io.BytesIO(raw), mode="r:gz") as t:
            exe = t.extractfile(binary.name).read()
    binary.parent.mkdir(parents=True, exist_ok=True)
    binary.write_bytes(exe)
    binary.chmod(0o755)
    if install:
        install_hooks(binary)


def install_hooks(binary):
    status = subprocess.run(["git", "config", "--get", "core.hooksPath"], capture_output=True)
    if status.returncode != 1:
        raise Blocked("Custom core.hooksPath detected. Integrate the checks manually.")
    hooks = common() / "hooks"
    hooks.mkdir(exist_ok=True)
    for name in HOOKS:
        path = hooks / name
        if path.is_symlink() or (path.exists() and MARKER.encode() not in path.read_bytes().splitlines()):
            raise Blocked("Existing Git hook found. Integrate the checks manually.")
    # Don't execute a hook implementation from whichever branch happens to be checked out.
    trusted = binary.parent / "privacy.py"
    shutil.copyfile(__file__, trusted)
    command = shlex.join([Path(sys.executable).as_posix(), "-I", trusted.as_posix()])
    for name in HOOKS:
        path = hooks / name
        arguments = ' "$1"' if name == "commit-msg" else ""
        path.write_bytes(f'#!/bin/sh\n{MARKER}\nexec {command} {name}{arguments}\n'.encode())
        path.chmod(0o755)


def check_text(text, label, old=False):
    for line_no, line in enumerate(text.splitlines(), 1):
        for addr in EMAIL.findall(line) if "@" in line else ():
            if PUBLIC_EMAIL.fullmatch(addr) or addr.lower() in ("noreply@anthropic.com", "test@example.com"):
                continue
            if re.fullmatch(r"icon_\d+x\d+@2x\.png", addr):
                continue
            raise Blocked(f"email at {label} line {line_no}")
        for rule, pattern in PERSONAL.items():
            if pattern.search(line):
                raise Blocked(f"{rule} at {label} line {line_no}")
        if not old and CONTEXT.search(line):
            raise Blocked(f"private account or session at {label} line {line_no}")


def identity(line):
    match = re.fullmatch(rb".* <([^<>]+)> \d+ [+-]\d{4}", line)
    if not match or not PUBLIC_EMAIL.fullmatch(match[1].decode("ascii")):
        raise Blocked("Non-public author, committer or tagger. Configure a GitHub noreply address.")


def gitleaks(folder, labels):
    # Numbered files in a clean directory keep untrusted config, filenames and
    # ignore directives out of the scan. Never relay raw subprocess diagnostics.
    binary = scanner()
    if not binary.is_file():
        raise Blocked("Gitleaks missing. Run tools/privacy.py install or setup.")
    env = {k: v for k, v in os.environ.items() if not k.startswith("GITLEAKS_")}
    result = subprocess.run([str(binary), "dir", "--redact=100", "--ignore-gitleaks-allow",
                             "--no-banner", "--no-color", "--exit-code=23", "--report-format=json",
                             "--report-path=-", "."], cwd=folder, env=env, capture_output=True, timeout=120)
    if result.returncode == 23:
        hit = json.loads(result.stdout)[0]
        label = labels.get(Path(hit["File"]).name, "scanned input")
        raise Blocked(f"Gitleaks at {label} line {int(hit['StartLine'])}")
    if result.returncode or b"ERR " in result.stderr or b"WRN " in result.stderr:
        raise Blocked("Gitleaks did not finish cleanly.")


def scan(items):
    with tempfile.TemporaryDirectory() as temp:
        labels = {}
        for label, raw, old in items:
            if b"\x00" in raw or raw.startswith(b"version https://git-lfs.github.com/spec/"):
                raise Blocked(f"Unreviewed binary or LFS object at {label}")
            check_text(raw.decode("utf-8-sig"), label, old)
            name = f"{len(labels)}.txt"
            labels[name] = label
            (Path(temp) / name).write_bytes(raw)
        gitleaks(temp, labels)
        print(f"Privacy checks passed ({len(labels)} inputs).")


def objects(ids):
    # git cat-file --batch uses a length header, so filenames and newlines in
    # the payload can never change how the next object is parsed.
    data = "".join(oid + "\n" for oid in ids).encode()
    sizes = git("cat-file", "--batch-check=%(objectsize)", data=data).splitlines()
    if len(sizes) != len(ids) or any(int(n) > 8 * 1024 * 1024 for n in sizes):
        raise Blocked("Missing or oversized Git object. Review it separately.")
    if sum(map(int, sizes)) > 128 * 1024 * 1024:
        raise Blocked("Scan exceeds the in-memory limit. Review the range.")
    stream = io.BytesIO(git("cat-file", "--batch", data=data))
    for oid in ids:
        actual, kind, size = stream.readline().split()
        content = stream.read(int(size))
        if actual.decode() != oid or stream.read(1) != b"\n":
            raise Blocked("Unreadable Git object.")
        yield oid, kind, content


def snapshots(commits):
    seen = {}
    paths = set()
    for commit in commits:
        rows = git("ls-tree", "-r", "-z", commit) if commit else git("ls-files", "-s", "-z")
        # A partial commit must not require staging unrelated documentation edits.
        if not commit:
            staged = set(git("diff", "--cached", "--no-renames", "--name-only", "-z").split(b"\0"))
        for record in rows.split(b"\0"):
            if not record:
                continue
            fields, path = record.split(b"\t", 1)
            mode, kind, oid = fields.decode().split()
            if not commit:
                oid, stage = kind, oid
                if stage != "0":
                    raise Blocked("Unmerged index.")
                if path not in staged:
                    continue
            if mode not in ("100644", "100755"):
                raise Blocked("Review symlinks and submodules separately.")
            path = path.decode()
            if path not in paths:
                # Exempt only the sample basename. Its contents still go through both scanners.
                if PATH_BLOCK.search(re.sub(r"(^|/)\.env\.example$", r"\1sample", path)):
                    raise Blocked(f"Private or packaged path at blob {oid[:12]}")
                check_text(path, f"path for {oid[:12]}")
                paths.add(path)
            if oid not in IMAGES:
                old = bool(commit) and oid[:12] in OLD_CONTEXT.get(path, set())
                seen[oid] = old and seen.get(oid, True)
    yield "Git paths", "\n".join(sorted(paths)).encode(), False
    for oid, _, content in objects(seen):
        yield "blob " + oid[:12], content, seen[oid]


def history(tips):
    if git("rev-parse", "--is-shallow-repository").strip() != b"false":
        raise Blocked("Full Git history is required.")
    commits = []
    for line in git("rev-list", "--parents", "--stdin", data=("\n".join(tips) + "\n").encode()).splitlines():
        oid, *parents = line.decode().split()
        if not parents and oid != PUBLIC_ROOT:
            raise Blocked("History outside the public root. Check the branches and tags being sent.")
        commits.append(oid)
    if not commits or PUBLIC_ROOT not in commits:
        raise Blocked("Missing public history.")
    tags = set()
    for oid in tips:
        while oid not in tags and git("cat-file", "-t", oid).strip() == b"tag":
            tags.add(oid)
            oid = git("cat-file", "tag", oid).splitlines()[0].split()[1].decode()
        if oid not in commits and oid not in tags:
            raise Blocked("Only commit targets can be published.")
    for oid, kind, raw in objects(commits + sorted(tags)):
        header, _, message = raw.partition(b"\n\n")
        fields = [b"author ", b"committer "] if kind == b"commit" else [b"tagger "]
        for field in fields:
            entries = [line for line in header.splitlines() if line.startswith(field)]
            if len(entries) != 1:
                raise Blocked("Missing or duplicate Git identity.")
            identity(entries[0])
        yield "metadata " + oid[:12], header + b"\n\n" + message, False
    yield from snapshots(commits)


def push():
    tips = set()
    names = []
    for line in sys.stdin.buffer:
        local, oid, remote, _ = line.split()
        if not re.fullmatch(rb"[0-9a-f]{40}", oid):
            raise Blocked("Invalid push input.")
        if oid != b"0" * 40:
            tips.add(oid.decode())
            names.append(remote)
    if tips:
        scan([("push ref names", b"\n".join(names), False), *history(sorted(tips))])


def application_files(path):
    # The MSI contains only the uncompressed .NET single-file app. Read the
    # manifest, never execute a downloaded program or extract named paths.
    if path.is_file() and path.name == "AgentFactory.exe":
        data = path.read_bytes()
        signature = bytes.fromhex("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae")
        marker = data.index(signature)
        stream = io.BytesIO(data)
        stream.seek(struct.unpack_from("<Q", data, marker - 8)[0])

        def string():
            length = 0
            for shift in range(0, 35, 7):
                byte = stream.read(1)[0]
                length |= (byte & 127) << shift
                if byte < 128 and length <= 4096:
                    return stream.read(length).decode()
            raise Blocked("Unsupported bundle manifest.")

        major, _, count = struct.unpack("<III", stream.read(12))
        if major != 6 or not 1 <= count <= 4096:
            raise Blocked("Unsupported bundle format.")
        string()  # bundle ID
        stream.read(40)  # runtimeconfig, deps and flags
        for _ in range(count):
            offset, length, compressed, _ = struct.unpack("<QQQB", stream.read(25))
            name = string()
            if compressed or offset + length > len(data):
                raise Blocked("Unexpected bundle entry.")
            if PATH_BLOCK.search(name):
                raise Blocked("Unexpected bundle path.")
            if name.startswith("AgentFactory") or name.endswith((".json", ".txt", ".config", ".xml")):
                yield name, data[offset:offset + length]
    else:
        for file in sorted(path.rglob("*")):
            if file.is_symlink() or PATH_BLOCK.search(file.name):
                raise Blocked("Unexpected packaged file.")
            text = file.suffix.lower() in (".plist", ".json", ".txt", ".config", ".xml", ".csv", ".md")
            if file.is_file() and (file.name.startswith("AgentFactory") or text):
                yield file.name, file.read_bytes()


def package(path):
    seen = set()
    for name, payload in application_files(path):
        seen.add(name)
        if name.endswith((".dll", ".exe")) or name == "AgentFactory":
            ascii_text = re.findall(rb"[\x20-\x7e]{5,}", payload)
            wide = re.findall(rb"(?:[\x20-\x7e]\x00){5,}", payload)
            payload = b"\n".join(ascii_text + [part.replace(b"\0", b"") for part in wide])
        yield "application payload", payload, False
    if not {"AgentFactory.dll", "AgentFactory.Core.dll"}.issubset(seen):
        raise Blocked("Application assemblies missing.")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=["install", "setup", *HOOKS, "check", "ci", "all", "notes", "package"])
    parser.add_argument("args", nargs="*")
    parser.add_argument("--archive")
    args = parser.parse_args()
    cmd = args.command
    if cmd in ("install", "setup"):
        setup(args.archive, cmd == "install")
        print("Installed verified Gitleaks " + VERSION + (" and Git hooks." if cmd == "install" else "."))
    elif cmd == "pre-commit":
        for key in ["GIT_AUTHOR_IDENT", "GIT_COMMITTER_IDENT"]:
            identity(git("var", key).rstrip())
        scan(snapshots([None]))
    elif cmd in ("commit-msg", "notes"):
        scan([(cmd, Path(args.args[0]).read_bytes(), False)])
    elif cmd == "pre-push":
        push()
    elif cmd == "package":
        scan(package(Path(args.args[0])))
    elif cmd == "all":
        # Only for a fresh CI checkout. A developer clone may also have private tags.
        refs = git("for-each-ref", "--format=%(objectname) %(refname)", "refs/heads", "refs/remotes/origin",
                   "refs/tags").splitlines()
        scan([("ref names", b"\n".join(refs), False),
              *history(sorted({line.split()[0].decode() for line in refs}))])
    else:
        tips = [git("rev-parse", "--verify", "HEAD").strip().decode()]
        if cmd == "ci":
            event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes())
            ref = event.get("ref") or ""
            details = [ref]
            if ref.startswith("refs/tags/"):
                tips.append(git("rev-parse", "--verify", "--end-of-options", ref).strip().decode())
            if "pull_request" in event:
                pr = event["pull_request"]
                details.extend(pr.get(field) or "" for field in ["title", "body"])
                details.append(pr.get("head", {}).get("ref", ""))
            scan([("event metadata", "\n".join(details).encode(), False), *history(tips)])
        else:
            scan(history(tips))


if __name__ == "__main__":
    try:
        main()
    except Blocked as error:
        print("Privacy check blocked:", error, file=sys.stderr)
        sys.exit(1)
    except Exception as error:
        # Even exception text may contain raw source, paths or commit identities.
        print("Privacy check incomplete:", type(error).__name__, file=sys.stderr)
        sys.exit(2)
