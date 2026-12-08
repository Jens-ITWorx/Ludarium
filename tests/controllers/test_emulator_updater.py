#!/usr/bin/env python3
"""Deterministic tests for the emulator updater sidecar (ADR 0098). Nothing here touches the network.

Run from this folder with: python -m unittest test_emulator_updater
"""
import json
import os
import sys
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "deploy"))
import emulator_updater as updater  # noqa: E402

REPORT = {"checkedAt": "2026-11-19T10:00:00+00:00", "components": [
    {"key": "eden", "installed": "sha256:" + "e" * 64, "latest": "v0.2.1-ls37", "updateAvailable": True, "canApply": True}]}


def settings(directory, token="secret-token"):
    return updater.Settings(updates=Path(directory), source=Path(directory) / "source", gitea_url="http://gitea.test:3000",
                            repository="Jens/Ludarium", token=token, interval=timedelta(days=7))


class Report(unittest.TestCase):
    def test_writes_the_report_whole_and_says_whether_pull_requests_work(self):
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(updater, "run_check", return_value=dict(REPORT)):
            updater.refresh_report(settings(directory))
            written = json.loads((Path(directory) / "report.json").read_text())
            self.assertEqual("eden", written["components"][0]["key"])
            self.assertTrue(written["pullRequests"])
            self.assertEqual([], [p.name for p in Path(directory).iterdir() if p.suffix == ".tmp"])

    def test_without_a_token_the_report_says_pull_requests_are_off(self):
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(updater, "run_check", return_value=dict(REPORT)):
            updater.refresh_report(settings(directory, token=""))
            self.assertFalse(json.loads((Path(directory) / "report.json").read_text())["pullRequests"])

    def test_a_fresh_report_is_not_checked_again(self):
        with tempfile.TemporaryDirectory() as directory:
            fresh = dict(REPORT, checkedAt=datetime.now(timezone.utc).isoformat())
            (Path(directory) / "report.json").write_text(json.dumps(fresh))
            self.assertFalse(updater.report_due(settings(directory)))
            stale = dict(REPORT, checkedAt=(datetime.now(timezone.utc) - timedelta(days=8)).isoformat())
            (Path(directory) / "report.json").write_text(json.dumps(stale))
            self.assertTrue(updater.report_due(settings(directory)))

    def test_a_missing_or_broken_report_is_due(self):
        with tempfile.TemporaryDirectory() as directory:
            self.assertTrue(updater.report_due(settings(directory)))
            (Path(directory) / "report.json").write_text("{not json")
            self.assertTrue(updater.report_due(settings(directory)))


class Requests(unittest.TestCase):
    def request(self, directory, key):
        folder = Path(directory) / "requests"
        folder.mkdir(exist_ok=True)
        (folder / f"{key}.json").write_text(json.dumps({"key": key, "requestedAt": "2026-11-19T10:00:00Z"}))

    def result(self, directory, key):
        return json.loads((Path(directory) / "requests" / f"{key}.result.json").read_text())

    def test_a_request_becomes_a_pull_request_and_the_request_is_cleared(self):
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(updater, "prepare_pull_request", return_value="http://gitea.test:3000/Jens/Ludarium/pulls/49") as prepare:
            self.request(directory, "eden")
            updater.process_requests(settings(directory))
            prepare.assert_called_once()
            self.assertEqual("eden", prepare.call_args.args[1])
            self.assertEqual({"state": "opened", "pullRequest": "http://gitea.test:3000/Jens/Ludarium/pulls/49"},
                             {k: v for k, v in self.result(directory, "eden").items() if k in ("state", "pullRequest")})
            self.assertFalse((Path(directory) / "requests" / "eden.json").exists())

    def test_an_unknown_key_is_refused_without_touching_git(self):
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(updater, "prepare_pull_request") as prepare:
            self.request(directory, "../../etc")
            self.request(directory, "snes9x")
            updater.process_requests(settings(directory))
            prepare.assert_not_called()
            self.assertEqual("failed", self.result(directory, "snes9x")["state"])

    def test_without_a_token_a_request_fails_with_a_reason(self):
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(updater, "prepare_pull_request") as prepare:
            self.request(directory, "eden")
            updater.process_requests(settings(directory, token=""))
            prepare.assert_not_called()
            self.assertIn("token", self.result(directory, "eden")["message"])

    def test_an_up_to_date_component_is_reported_as_such(self):
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(updater, "prepare_pull_request", return_value=None):
            self.request(directory, "dolphin")
            updater.process_requests(settings(directory))
            self.assertEqual("up-to-date", self.result(directory, "dolphin")["state"])

    def test_a_failure_never_leaks_the_token(self):
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(updater, "prepare_pull_request", side_effect=RuntimeError("push to http://x:secret-token@gitea failed")):
            self.request(directory, "eden")
            updater.process_requests(settings(directory))
            result = self.result(directory, "eden")
            self.assertEqual("failed", result["state"])
            self.assertNotIn("secret-token", json.dumps(result))


class PullRequest(unittest.TestCase):
    def test_moves_the_pin_on_a_branch_and_opens_the_pull_request(self):
        calls = []

        def git(args, cwd=None, token=None):
            calls.append(args)
            if args[:2] == ["status", "--porcelain"]:
                return " M Dockerfile.eden-controller\n"
            return ""

        def apply(root, key):
            return "# Update Eden image v0.2.1-ls37\n\nPins moved."

        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(updater, "git", side_effect=git), \
                mock.patch.object(updater, "apply_update", side_effect=apply), \
                mock.patch.object(updater, "gitea_post", return_value={"html_url": "http://gitea.test:3000/Jens/Ludarium/pulls/49"}) as post:
            url = updater.prepare_pull_request(settings(directory), "eden", now=datetime(2026, 11, 19, tzinfo=timezone.utc))

        self.assertEqual("http://gitea.test:3000/Jens/Ludarium/pulls/49", url)
        self.assertEqual("clone", calls[0][0])
        self.assertIn(["checkout", "-b", "updates/eden-20261119"], calls)
        self.assertTrue(any(c[0] == "push" for c in calls))
        body = post.call_args.args[2]
        self.assertEqual("updates/eden-20261119", body["head"])
        self.assertEqual("main", body["base"])
        self.assertEqual("Update Eden image v0.2.1-ls37", body["title"])

    def test_nothing_to_move_opens_nothing(self):
        def git(args, cwd=None, token=None):
            return ""

        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(updater, "git", side_effect=git), \
                mock.patch.object(updater, "apply_update", return_value=None), \
                mock.patch.object(updater, "gitea_post") as post:
            self.assertIsNone(updater.prepare_pull_request(settings(directory), "eden"))
            post.assert_not_called()


if __name__ == "__main__":
    unittest.main()
