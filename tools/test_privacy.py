"""End-to-end tests with throwaway Git repositories. No network or live credentials."""
import hashlib
import json
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
import tempfile
import unittest

SOURCE = Path(__file__).with_name("privacy.py")
policy = runpy.run_path(str(SOURCE))
BINARY = policy["scanner"]()
PUBLIC = "123+tester@" + "users.noreply.github.com"
EMAIL = "somebody@" + "example.invalid"
KEY = "ghp_" + hashlib.sha256(b"local test only").hexdigest()[:36]


class PrivacyTests(unittest.TestCase):
    def run_command(self, *args, blocked=None, stdin="", extra=None):
        result = subprocess.run(args, cwd=self.repo, capture_output=True, input=stdin.encode(),
                                env={**self.env, **(extra or {})}, timeout=60)
        output = (result.stdout + result.stderr).decode(errors="replace")
        if EMAIL in output or KEY in output:
            self.fail("Synthetic data reached the log")
        if blocked:
            self.assertNotEqual(0, result.returncode)
            self.assertIn(blocked, output)
        else:
            self.assertEqual(0, result.returncode, output)
        return result.stdout.decode().strip()

    def git(self, *args, **kwargs):
        return self.run_command("git", *args, **kwargs)

    def cli(self, *args, **kwargs):
        return self.run_command(sys.executable, "-I", str(self.script), *args, **kwargs)

    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="git privacy ")
        self.addCleanup(temp.cleanup)
        self.repo = Path(temp.name) / "work"
        self.repo.mkdir()
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        self.env.update(GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1", GIT_ALLOW_PROTOCOL="file")
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.name", "Test")
        self.git("config", "user.email", PUBLIC)
        self.git("init", "-q", "--bare", "../public.git")
        self.git("remote", "add", "origin", "../public.git")
        self.git("commit", "--allow-empty", "-qm", "root")
        self.root = self.git("rev-parse", "HEAD")
        # Give only this disposable repository its own public root.
        self.script = Path(temp.name) / "policy.py"
        self.script.write_text(SOURCE.read_text("utf-8").replace(policy["PUBLIC_ROOT"], self.root), "utf-8")
        self.bin = self.repo / ".git" / "privacy" / policy["VERSION"] / BINARY.name
        self.bin.parent.mkdir(parents=True)
        shutil.copy2(BINARY, self.bin)
        self.run_command(sys.executable, "-I", "-c",
                         "import runpy,sys; p=runpy.run_path(sys.argv[1]); p['install_hooks'](p['scanner']())",
                         str(self.script))

    def stage(self, text, name="demo.txt"):
        path = self.repo / name
        path.write_text(text, encoding="utf-8")
        self.git("add", "--", name)
        return path

    def test_partial_staging_and_clean_example(self):
        path = self.stage(KEY)
        path.write_text("clean")
        self.git("commit", "-qm", "test", blocked="Gitleaks")
        self.stage("clean").write_text(KEY)
        self.stage("API_KEY=", ".env.example")
        self.git("commit", "-qm", "ok")
        self.git("push", "origin", "main")
        self.cli("check")

    def test_identities_commit_message_and_private_files(self):
        self.stage(EMAIL)
        self.git("commit", "-qm", "test", blocked="email")
        self.stage("clean")
        self.git("commit", "-qm", "test", blocked="Non-public", extra={"GIT_AUTHOR_EMAIL": EMAIL})
        self.git("commit", "-qm", "test", blocked="Non-public", extra={"GIT_COMMITTER_EMAIL": EMAIL})
        self.git("commit", "-qm", EMAIL, blocked="email")
        self.stage("clean", ".env.local")
        self.git("commit", "-qm", "test", blocked="Private or packaged path")

    def test_intermediate_leak_multiple_refs_and_deletion(self):
        self.stage(KEY)
        self.git("commit", "--no-verify", "-qm", "added")
        self.stage("clean")
        self.git("commit", "--no-verify", "-qm", "removed")
        self.git("tag", "safe", self.root)
        self.git("push", "origin", "safe", "main", blocked="Gitleaks")
        self.cli("check", blocked="Gitleaks")
        self.git("push", "origin", "safe")
        self.git("push", "origin", "--delete", "safe")

    def test_old_tag_and_hidden_email(self):
        self.git("tag", "-a", "bad", "-m", "ok", extra={"GIT_COMMITTER_EMAIL": EMAIL})
        self.git("push", "origin", "bad", blocked="Non-public")
        self.git("tag", "-a", "notes", "-m", EMAIL)
        self.git("push", "origin", "notes", blocked="email")
        self.git("commit", "--no-verify", "--allow-empty", "-qm", "meta", extra={"GIT_AUTHOR_EMAIL": EMAIL})
        self.git("push", "origin", "main", blocked="Non-public")
        self.git("checkout", "-q", "--orphan", "old")
        self.git("commit", "--no-verify", "--allow-empty", "-qm", "private root")
        self.git("tag", "private-tag")
        self.git("push", "origin", "private-tag", blocked="public root")

    def test_ci_and_missing_scanner(self):
        event = self.repo / "event.json"
        extra = {"GITHUB_EVENT_PATH": str(event)}
        event.write_text(json.dumps({"pull_request": {"title": "ok", "body": EMAIL}}))
        self.cli("ci", blocked="email", extra=extra)
        event.write_text(json.dumps({"ref": "refs/heads/main"}))
        self.cli("ci", extra=extra)
        self.cli("all")
        self.bin.unlink()
        self.cli("check", blocked="Gitleaks missing")

    def test_personal_data(self):
        for text in ["+420 " + "000 000 000", "C:\\Users\\" + "tester\\file",
                     "billing " + "account " + "test", "CZ" + "0" * 22]:
            with self.assertRaises(policy["Blocked"]):
                policy["check_text"](text, "sample")

    def test_release_payload_and_notes(self):
        folder = self.repo / "payload"
        folder.mkdir()
        (folder / "AgentFactory.dll").write_bytes("clean string".encode("utf-16le"))
        core = folder / "AgentFactory.Core.dll"
        core.write_bytes(KEY.encode("utf-16le"))
        self.cli("package", str(folder), blocked="Gitleaks")
        core.write_bytes(b"clean string")
        self.cli("package", str(folder))
        (folder / ".env").write_text("empty")
        self.cli("package", str(folder), blocked="Unexpected packaged file")
        notes = self.repo / "release.md"
        notes.write_text(EMAIL)
        self.cli("notes", str(notes), blocked="email")


if __name__ == "__main__":
    unittest.main()
