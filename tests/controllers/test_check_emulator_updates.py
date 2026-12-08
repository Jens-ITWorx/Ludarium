#!/usr/bin/env python3
"""Deterministic tests for the emulator update check. Nothing here touches the network.

Run with: python -m unittest discover -s tests/controllers -t .
"""
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "deploy"))
import check_emulator_updates as check  # noqa: E402

DOCKERFILE = """ARG EMULATORJS_VERSION=4.2.3
ARG EMULATORJS_SHA256=aaaa
ARG PLAYJS_SOURCE_COMMIT=1111111111111111111111111111111111111111
ARG N64WASM_COMMIT=2222222222222222222222222222222222222222
ARG N64WASM_JS_SHA256=j1
ARG N64WASM_WASM_SHA256=w1
ARG N64WASM_ASSETS_SHA256=a1
ARG N64WASM_LICENSE_SHA256=l1
RUN printf 'EmulatorJS 4.2.3 metadata'
"""
NEW_COMMIT = "3" * 40


class Pins(unittest.TestCase):
    def test_reads_the_build_arguments(self):
        args = check.pinned_args(DOCKERFILE)
        self.assertEqual("4.2.3", args["EMULATORJS_VERSION"])
        self.assertEqual("2" * 40, args["N64WASM_COMMIT"])

    def test_compares_versions_as_numbers(self):
        self.assertTrue(check.is_newer("4.10.0", "4.2.3"))
        self.assertFalse(check.is_newer("4.2.3", "4.2.3"))
        self.assertFalse(check.is_newer("4.2.2", "4.2.3"))

    def test_refuses_what_could_not_be_a_pin(self):
        for bad in ("4.2.3; rm -rf /", "latest", "../4.2.3", ""):
            with self.assertRaises(ValueError):
                check.check_version(bad)
        for bad in ("abc", "1" * 39, "G" * 40):
            with self.assertRaises(ValueError):
                check.check_commit(bad)


class Report(unittest.TestCase):
    def test_a_failed_lookup_does_not_hide_the_rest(self):
        def lookup(url):
            if "EmulatorJS" in url:
                return {"tag_name": "v4.3.0"}
            if "Play-" in url:
                raise OSError("rate limited")
            return [{"sha": "2" * 40}]

        with mock.patch.object(check, "get_json", side_effect=lookup), \
                mock.patch.object(check, "registry_latest", side_effect=OSError("offline")):
            result = {item["key"]: item for item in check.report(check.pinned_args(DOCKERFILE))["components"]}

        self.assertTrue(result["emulatorjs"]["updateAvailable"])
        self.assertEqual("4.3.0", result["emulatorjs"]["latest"])
        self.assertFalse(result["playjs"]["updateAvailable"])
        self.assertIn("rate limited", result["playjs"]["error"])
        self.assertFalse(result["n64wasm"]["updateAvailable"])


class Apply(unittest.TestCase):
    def tree(self, directory):
        root = Path(directory)
        (root / "deploy").mkdir()
        (root / "Dockerfile").write_bytes(DOCKERFILE.encode())
        (root / "Dockerfile.unraid").write_bytes(DOCKERFILE.replace("\n", "\r\n").encode())
        (root / "deploy/run-managed-validation.sh").write_bytes(b"emulatorjs_version=4.2.3\nemulatorjs_sha256=aaaa\n")
        return root

    def test_a_release_moves_version_and_hash_everywhere_and_keeps_line_endings(self):
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(check, "latest_release", return_value="4.3.0"), \
                mock.patch.object(check, "sha256_of", return_value="bbbb") as download:
            root = self.tree(directory)
            changes, title = check.changes_for("emulatorjs", check.pinned_args(DOCKERFILE))
            changed = check.apply_changes(root, changes)

            self.assertEqual("EmulatorJS 4.3.0", title)
            self.assertIn("v4.3.0/4.3.0.7z", download.call_args.args[0])
            self.assertEqual(["Dockerfile", "Dockerfile.unraid", "deploy/run-managed-validation.sh"], changed)
            unraid = (root / "Dockerfile.unraid").read_bytes().decode()
            self.assertIn("ARG EMULATORJS_VERSION=4.3.0\r\n", unraid)
            self.assertIn("ARG EMULATORJS_SHA256=bbbb\r\n", unraid)
            self.assertIn("EmulatorJS 4.3.0 metadata", unraid)
            self.assertIn("ARG PLAYJS_SOURCE_COMMIT=" + "1" * 40, unraid)
            self.assertIn("emulatorjs_sha256=bbbb", (root / "deploy/run-managed-validation.sh").read_text())

    def test_an_older_or_equal_release_changes_nothing(self):
        with mock.patch.object(check, "latest_release", return_value="4.2.3"), \
                mock.patch.object(check, "sha256_of") as download:
            self.assertEqual(([], None), check.changes_for("emulatorjs", check.pinned_args(DOCKERFILE)))
            download.assert_not_called()

    def test_n64wasm_hashes_every_file_of_the_new_commit(self):
        with mock.patch.object(check, "latest_commit", return_value=NEW_COMMIT), \
                mock.patch.object(check, "sha256_of", side_effect=lambda url: "h-" + url.rsplit("/", 1)[1]) as download:
            changes, title = check.changes_for("n64wasm", check.pinned_args(DOCKERFILE))

        self.assertEqual(f"N64Wasm {NEW_COMMIT[:10]}", title)
        self.assertEqual(("2" * 40, NEW_COMMIT), changes[0])
        self.assertIn(("j1", "h-n64wasm.js"), changes)
        self.assertIn(("l1", "h-LICENSE"), changes)
        self.assertEqual(4, download.call_count)

    def test_an_unknown_component_is_refused(self):
        with self.assertRaises(ValueError):
            check.changes_for("snes9x", check.pinned_args(DOCKERFILE))

    def test_the_pull_request_warns_about_savestates(self):
        text = check.pull_request_text("EmulatorJS 4.3.0", ["Dockerfile"])
        self.assertIn("savestates", text)
        self.assertIn("`Dockerfile`", text)


OLD_EDEN = "sha256:" + "e" * 64
NEW_EDEN = "sha256:" + "f" * 64
OLD_DOLPHIN = "sha256:" + "d" * 64
NEW_DOLPHIN = "sha256:" + "c" * 64


def sidecar_tree(directory):
    root = Path(directory)
    (root / "deploy").mkdir()
    (root / "src/Ludarium.Application").mkdir(parents=True)
    (root / "Dockerfile.eden-controller").write_text(f"FROM lscr.io/linuxserver/eden@{OLD_EDEN}\n")
    (root / "Dockerfile.dolphin-controller").write_text(f"FROM lscr.io/linuxserver/dolphin:2606-ls78@{OLD_DOLPHIN}\n")
    (root / "deploy/compose.switch.yml").write_text("image: ${SWITCH_IMAGE:-ludarium/eden-controller:0.4.10-rc.1}\n")
    (root / "deploy/run-eden-security-gate.sh").write_text('image="ludarium/eden-controller:0.4.10-rc.1"\n')
    (root / "src/Ludarium.Application/EmulatorInventory.cs").write_text(
        f'DolphinImage = "2606-ls78";\nEdenImage = "{OLD_EDEN}";\n')
    (root / "VERSION").write_bytes(b"0.4.38-rc.1\r\n")
    (root / "deploy/compose.yml").write_text("image: ${LUDARIUM_IMAGE:-ludarium/ludarium:0.4.38-rc.1}\n")
    return root


class Sidecars(unittest.TestCase):
    def test_reads_the_sidecar_pins(self):
        with tempfile.TemporaryDirectory() as directory:
            pins = check.sidecar_pins(sidecar_tree(directory))
        self.assertEqual(OLD_EDEN, pins["eden"]["digest"])
        self.assertEqual("0.4.10-rc.1", pins["eden"]["tag"])
        self.assertEqual("2606-ls78", pins["dolphin"]["version"])
        self.assertEqual(OLD_DOLPHIN, pins["dolphin"]["digest"])

    def test_reports_sidecars_by_digest_and_version_label(self):
        upstream = {"linuxserver/eden": {"digest": NEW_EDEN, "version": "v0.0.5-ls60"},
                    "linuxserver/dolphin": {"digest": OLD_DOLPHIN, "version": "2606-ls78"}}
        with tempfile.TemporaryDirectory() as directory,                 mock.patch.object(check, "get_json", side_effect=OSError("offline")),                 mock.patch.object(check, "registry_latest", side_effect=lambda repo: upstream[repo]):
            root = sidecar_tree(directory)
            result = {item["key"]: item for item in check.report(check.pinned_args(DOCKERFILE), root)["components"]}

        self.assertTrue(result["eden"]["updateAvailable"])
        self.assertEqual("v0.0.5-ls60", result["eden"]["latest"])
        self.assertFalse(result["dolphin"]["updateAvailable"])
        self.assertIn("offline", result["emulatorjs"]["error"])

    def test_moving_eden_moves_the_digest_and_raises_the_sidecar_tag(self):
        with tempfile.TemporaryDirectory() as directory,                 mock.patch.object(check, "registry_latest", return_value={"digest": NEW_EDEN, "version": "v0.0.5-ls60"}):
            root = sidecar_tree(directory)
            changes, title = check.changes_for("eden", check.pinned_args(DOCKERFILE), root)
            check.apply_changes(root, changes)
            self.assertEqual("Eden image v0.0.5-ls60", title)
            self.assertIn(NEW_EDEN, (root / "Dockerfile.eden-controller").read_text())
            self.assertIn(NEW_EDEN, (root / "src/Ludarium.Application/EmulatorInventory.cs").read_text())
            self.assertIn("eden-controller:0.4.11-rc.1", (root / "deploy/compose.switch.yml").read_text())
            self.assertIn("eden-controller:0.4.11-rc.1", (root / "deploy/run-eden-security-gate.sh").read_text())

    def test_moving_dolphin_moves_tag_and_digest(self):
        with tempfile.TemporaryDirectory() as directory,                 mock.patch.object(check, "registry_latest", return_value={"digest": NEW_DOLPHIN, "version": "2611-ls82"}):
            root = sidecar_tree(directory)
            changes, title = check.changes_for("dolphin", check.pinned_args(DOCKERFILE), root)
            check.apply_changes(root, changes)
            self.assertEqual("Dolphin image 2611-ls82", title)
            self.assertIn(f"dolphin:2611-ls82@{NEW_DOLPHIN}", (root / "Dockerfile.dolphin-controller").read_text())
            self.assertIn('DolphinImage = "2611-ls82"', (root / "src/Ludarium.Application/EmulatorInventory.cs").read_text())

    def test_an_unchanged_sidecar_changes_nothing(self):
        with tempfile.TemporaryDirectory() as directory,                 mock.patch.object(check, "registry_latest", return_value={"digest": OLD_EDEN, "version": "v0.0.4"}):
            root = sidecar_tree(directory)
            self.assertEqual(([], None), check.changes_for("eden", check.pinned_args(DOCKERFILE), root))

    def test_refuses_registry_answers_that_could_not_be_a_pin(self):
        for bad in ("sha256:abc", "latest", "sha256:" + "G" * 64):
            with self.assertRaises(ValueError):
                check.check_digest(bad)
        for bad in ("v1; rm -rf /", "", "a" * 80):
            with self.assertRaises(ValueError):
                check.check_label(bad)


OLD_EGLANTINE_SHA = "8" * 64
NEW_EGLANTINE_SHA = "9" * 64


def eglantine_tree(directory):
    root = sidecar_tree(directory)
    (root / "tests/Ludarium.ArchitectureTests").mkdir(parents=True)
    (root / "Dockerfile.eglantine-controller").write_bytes(
        (f"FROM lscr.io/linuxserver/eden@{OLD_EDEN}\r\nARG EGLANTINE_VERSION=v0.1.0-rc4\r\n"
         f"ARG EGLANTINE_SHA256={OLD_EGLANTINE_SHA}\r\n").encode())
    with (root / "deploy/compose.switch.yml").open("a") as compose:
        compose.write("image: ${SWITCH2_IMAGE:-ludarium/eglantine-controller:0.1.0-rc.1}\n")
    (root / "deploy/run-eglantine-security-gate.sh").write_text('image="ludarium/eglantine-controller:0.1.0-rc.1"\n')
    (root / "tests/Ludarium.ArchitectureTests/DependencyTests.cs").write_text(f'"{OLD_EGLANTINE_SHA}"\n')
    return root


class Eglantine(unittest.TestCase):
    def test_reads_the_eglantine_pins(self):
        with tempfile.TemporaryDirectory() as directory:
            pins = check.eglantine_pins(eglantine_tree(directory))
        self.assertEqual({"version": "v0.1.0-rc4", "sha256": OLD_EGLANTINE_SHA, "tag": "0.1.0-rc.1"}, pins)

    def test_reports_the_newest_full_release(self):
        with tempfile.TemporaryDirectory() as directory,                 mock.patch.object(check, "get_json", side_effect=lambda url: {"tag_name": "v0.1.0"}) as lookup,                 mock.patch.object(check, "registry_latest", side_effect=OSError("offline")):
            root = eglantine_tree(directory)
            result = {item["key"]: item for item in check.report(check.pinned_args(DOCKERFILE), root)["components"]}
        self.assertIn("https://api.github.com/repos/Eglantine-Community/Eglantine/releases/latest",
                      [call.args[0] for call in lookup.call_args_list])
        self.assertEqual("v0.1.0-rc4", result["eglantine"]["installed"])
        self.assertEqual("v0.1.0", result["eglantine"]["latest"])
        self.assertTrue(result["eglantine"]["updateAvailable"])

    def test_a_missing_sidecar_is_reported_not_fatal(self):
        with tempfile.TemporaryDirectory() as directory,                 mock.patch.object(check, "get_json", side_effect=OSError("offline")),                 mock.patch.object(check, "registry_latest", side_effect=OSError("offline")):
            result = {item["key"]: item for item in
                      check.report(check.pinned_args(DOCKERFILE), sidecar_tree(directory))["components"]}
        self.assertFalse(result["eglantine"]["canApply"])
        self.assertIn("error", result["eglantine"])

    def test_refuses_a_pre_release_or_an_odd_tag(self):
        for answer in ({"tag_name": "v0.2.0-rc1", "prerelease": True}, {"tag_name": "nightly-2026-11-19"},
                       {"tag_name": "v1; rm -rf /"}, [{"tag_name": "v0.1.0"}]):
            with mock.patch.object(check, "get_json", return_value=answer), self.assertRaises(ValueError):
                check.latest_eglantine()

    def test_moving_eglantine_moves_version_hash_and_sidecar_tag_only(self):
        with tempfile.TemporaryDirectory() as directory,                 mock.patch.object(check, "get_json", return_value={"tag_name": "v0.1.0"}),                 mock.patch.object(check, "sha256_of", return_value=NEW_EGLANTINE_SHA) as download:
            root = eglantine_tree(directory)
            changes, title = check.changes_for("eglantine", check.pinned_args(DOCKERFILE), root)
            changed = check.apply_changes(root, changes, check.EGLANTINE_FILES)
            self.assertEqual("Eglantine v0.1.0", title)
            self.assertEqual("https://github.com/Eglantine-Community/Eglantine/releases/download/v0.1.0/"
                             "eglantine-linux-x86_64.tar.gz", download.call_args.args[0])
            dockerfile = (root / "Dockerfile.eglantine-controller").read_bytes().decode()
            self.assertIn("ARG EGLANTINE_VERSION=v0.1.0\r\n", dockerfile)
            self.assertIn(f"ARG EGLANTINE_SHA256={NEW_EGLANTINE_SHA}\r\n", dockerfile)
            self.assertIn(OLD_EDEN, dockerfile)
            self.assertIn("eglantine-controller:0.1.1-rc.1", (root / "deploy/compose.switch.yml").read_text())
            self.assertIn("eden-controller:0.4.10-rc.1", (root / "deploy/compose.switch.yml").read_text())
            self.assertIn("eglantine-controller:0.1.1-rc.1", (root / "deploy/run-eglantine-security-gate.sh").read_text())
            self.assertIn(NEW_EGLANTINE_SHA, (root / "tests/Ludarium.ArchitectureTests/DependencyTests.cs").read_text())
            self.assertNotIn("Dockerfile.eden-controller", changed)

    def test_an_unchanged_release_downloads_nothing(self):
        with tempfile.TemporaryDirectory() as directory,                 mock.patch.object(check, "get_json", return_value={"tag_name": "v0.1.0-rc4"}),                 mock.patch.object(check, "sha256_of") as download:
            root = eglantine_tree(directory)
            self.assertEqual(([], None), check.changes_for("eglantine", check.pinned_args(DOCKERFILE), root))
            download.assert_not_called()

    def test_moving_the_eden_base_leaves_the_switch_2_sidecar_alone(self):
        with tempfile.TemporaryDirectory() as directory,                 mock.patch.object(check, "registry_latest", return_value={"digest": NEW_EDEN, "version": "v0.0.5-ls60"}):
            root = eglantine_tree(directory)
            changes, _ = check.changes_for("eden", check.pinned_args(DOCKERFILE), root)
            check.apply_changes(root, changes)
            self.assertIn(OLD_EDEN, (root / "Dockerfile.eglantine-controller").read_text())
            self.assertIn("eglantine-controller:0.1.0-rc.1", (root / "deploy/compose.switch.yml").read_text())


class Release(unittest.TestCase):
    def test_raises_the_release_everywhere_and_keeps_line_endings(self):
        with tempfile.TemporaryDirectory() as directory:
            root = sidecar_tree(directory)
            old, new, changed = check.bump_release(root)
            self.assertEqual(("0.4.38-rc.1", "0.4.39-rc.1"), (old, new))
            self.assertEqual(b"0.4.39-rc.1\r\n", (root / "VERSION").read_bytes())
            self.assertIn("ludarium:0.4.39-rc.1", (root / "deploy/compose.yml").read_text())
            self.assertIn("VERSION", changed)

    def test_next_release_keeps_the_prerelease_label(self):
        self.assertEqual("0.4.39-rc.1", check.next_release("0.4.38-rc.1"))
        self.assertEqual("1.2.4", check.next_release("1.2.3"))
        with self.assertRaises(ValueError):
            check.next_release("latest")


if __name__ == "__main__":
    unittest.main()
