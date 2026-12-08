#!/usr/bin/env python3
"""Deterministic tests for the Switch 2 (Eglantine) sidecar controller (ADR 0099).

Run with: python -m unittest discover -s tests/controllers -t .
"""
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))

from test_ludarium_sidecar import load_controller  # noqa: E402

OPEN_MODULE = "NVRM version: NVIDIA UNIX Open Kernel Module for x86_64  575.64.05  Release Build  (dvs-builder@U16-I3-B03-4-3)  Tue Jun 10 18:42:11 UTC 2025\nGCC version:  gcc version 12.2.0\n"
PROPRIETARY = "NVRM version: NVIDIA UNIX x86_64 Kernel Module  575.64.05  Tue Jun 10 18:57:33 UTC 2025\nGCC version:  gcc version 12.2.0\n"


def controller():
    module, root = load_controller("eglantine_controller", "eglantine-controller.py",
                                   "LUDARIUM_EGLANTINE_CONTROL_TOKEN")
    return module, root


class EglantineIdentityTests(unittest.TestCase):
    def test_runtime_mirrors_eden_for_switch_2(self):
        module, root = controller()
        runtime = module.RUNTIME
        self.assertEqual(runtime.name, "eglantine")
        self.assertEqual(runtime.process_name, "eglantine")
        self.assertIsNone(runtime.platforms)
        self.assertEqual(runtime.extensions, {".xci", ".nsp", ".nup"})
        self.assertEqual(set(runtime.hotkeys), {"pause-resume", "fullscreen"})
        self.assertEqual(runtime.save_mode, "native-persistent")
        self.assertEqual(runtime.save_root, "/config/.local/share/eglantine")
        self.assertEqual(runtime.save_paths, ("nand/user/save",))
        self.assertEqual(runtime.launch_argv("/games/a.xci"),
                         ["/usr/bin/eglantine", "-f", "-g", "/games/a.xci"])
        self.assertIn("eglantine", runtime.window_name)
        self.assertEqual(Path(runtime.games), root)

    def test_refuses_to_serve_without_a_token(self):
        module, _ = load_controller("eglantine_untokened", "eglantine-controller.py",
                                    "LUDARIUM_EGLANTINE_CONTROL_TOKEN", token="")
        with self.assertRaises(SystemExit):
            module.main()


class DriverGuardTests(unittest.TestCase):
    def setUp(self):
        self.module, _ = controller()
        self.directory = Path(tempfile.mkdtemp(prefix="ludarium-nvidia-"))
        self.image = self.directory / "nvidia-driver-version"
        self.host = self.directory / "version"

    def check(self):
        return self.module.require_matching_driver(str(self.image), str(self.host))

    def test_reads_both_kernel_module_formats(self):
        self.assertEqual(self.module.host_driver_version(PROPRIETARY), "575.64.05")
        self.assertEqual(self.module.host_driver_version(OPEN_MODULE), "575.64.05")
        self.assertIsNone(self.module.host_driver_version("garbage"))
        self.assertIsNone(self.module.host_driver_version(""))

    def test_accepts_the_matching_driver(self):
        self.image.write_text("575.64.05\n")
        self.host.write_text(PROPRIETARY)
        self.assertEqual(self.check(), "575.64.05")

    def test_refuses_a_different_host_driver_and_names_the_remedy(self):
        self.image.write_text("575.64.05\n")
        self.host.write_text(PROPRIETARY.replace("575.64.05", "580.82.07"))
        with self.assertRaises(self.module.DriverMismatch) as caught:
            self.check()
        message = str(caught.exception)
        self.assertIn("580.82.07", message)
        self.assertIn("575.64.05", message)
        self.assertIn("rebuild the Switch 2 image", message)

    def test_refuses_when_no_nvidia_driver_is_visible(self):
        self.image.write_text("575.64.05\n")
        with self.assertRaises(self.module.DriverMismatch) as caught:
            self.check()
        self.assertIn("NVIDIA runtime", str(caught.exception))

    def test_refuses_when_the_image_records_no_version(self):
        self.host.write_text(PROPRIETARY)
        with self.assertRaises(self.module.DriverMismatch):
            self.check()
        self.image.write_text("not-a-version\n")
        with self.assertRaises(self.module.DriverMismatch):
            self.check()

    def test_a_mismatch_reaches_the_control_surface_as_unavailable(self):
        # DriverMismatch is an OSError, which the shared surface answers with 503 and the detail.
        self.assertTrue(issubclass(self.module.DriverMismatch, OSError))

    def test_launch_refuses_before_starting_any_process(self):
        runtime = self.module.RUNTIME
        with mock.patch.object(self.module, "require_matching_driver",
                               side_effect=self.module.DriverMismatch("mismatch")), \
                mock.patch.object(self.module.sidecar.subprocess, "Popen") as popen, \
                mock.patch.object(self.module.sidecar, "runtime_environment",
                                  return_value={"DISPLAY": ":1"}):
            with self.assertRaises(self.module.DriverMismatch):
                runtime.launch("/games/a.xci")
            popen.assert_not_called()

    def test_launch_proceeds_when_the_driver_matches(self):
        runtime = self.module.RUNTIME
        process = mock.Mock(pid=4242)
        process.poll.return_value = None
        with mock.patch.object(self.module, "require_matching_driver", return_value="575.64.05"), \
                mock.patch.object(self.module.sidecar.subprocess, "Popen", return_value=process) as popen, \
                mock.patch.object(self.module.sidecar, "runtime_environment",
                                  return_value={"DISPLAY": ":1"}), \
                mock.patch.object(self.module.sidecar.time, "sleep"):
            self.assertEqual(runtime.launch("/games/a.xci"), 4242)
        argv = popen.call_args.args[0]
        self.assertEqual(argv[-4:], ["/usr/bin/eglantine", "-f", "-g", "/games/a.xci"])
        runtime.active = None


if __name__ == "__main__":
    unittest.main()
