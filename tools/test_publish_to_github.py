"""Offline wrapper checks. Run with: python3 -B tools/test_publish_to_github.py"""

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
from unittest.mock import patch
import zipfile


ROOT = Path(__file__).resolve().parents[1]
APP = "SimpleAppHub"
VERSION = "1.2.3"
RIDS = "win-x64 win-x86 win-arm64 linux-x64 linux-arm64 osx-x64 osx-arm64".split()


class Publisher(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="publish test ")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name) / "app checkout"
        self.driver = self.root / "tools" / "publish_to_github.py"
        self.driver.parent.mkdir(parents=True)
        shutil.copyfile(ROOT / "tools" / self.driver.name, self.driver)
        shared = Path("SimpleUpdate/tools/publish.py")
        (self.root.parent / shared.parent).mkdir(parents=True)
        shutil.copyfile(ROOT.parent / shared, self.root.parent / shared)

    def test_launchers_forward_arguments_and_exit_status(self):
        # No project/config here: even a broken launcher cannot build or publish this fixture.
        shells = {"bat": [os.environ["COMSPEC"], "/d", "/c", "call"]} if os.name == "nt" else {}
        if os.name != "nt" or shutil.which("sh"):
            shells["sh"] = ["sh"]
        for ext, shell in shells.items():
            with self.subTest(ext=ext):
                launcher = self.root / ("publish_to_github." + ext)
                shutil.copyfile(ROOT / launcher.name, launcher)
                args = [*shell, str(launcher), VERSION, "--package-only", "unsupported rid"]
                result = subprocess.run(args, cwd=self.root.parent, capture_output=True, text=True,
                                        env=dict(os.environ, SIMPLEUPDATE_PYTHON=sys.executable))
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("Supported RIDs:", result.stderr)  # Not usage: the RID remained one argument.

    def test_package_publish_and_upload_only_retry(self):
        project = self.root / APP
        project.mkdir()
        csproj = project / (APP + ".csproj")
        manifest = project / "app.manifest"
        config = project / "simpleupdate.json"
        for path in (csproj, manifest, config):
            shutil.copyfile(ROOT / APP / path.name, path)
        slug = json.loads(config.read_bytes())["repository"].split("github.com/")[1].rstrip("/")

        calls, builds = [], []
        draft = {}
        bad_digest = True

        def fake_tool(argv, **kwargs):
            exe, *args = argv
            calls.append((exe, *args[:2]))
            self.assertEqual(Path(kwargs["cwd"]), self.root)
            output = ""
            if exe == "dotnet":
                self.assertEqual(args[:2], ["publish", str(csproj)])
                rid, out = args[args.index("-r") + 1], Path(args[args.index("-o") + 1])
                builds.append(rid)
                (out / (APP + (".exe" if rid.startswith("win-") else ""))).write_bytes(b"fixture")
                shutil.copyfile(config, out / config.name)
            elif exe == "git":
                self.assertEqual(args, ["rev-parse", "HEAD"])
                output = "test-sha"
            else:
                self.assertEqual(exe, "fake-gh")
                if args[:2] == ["auth", "status"]:
                    pass
                elif args[:3] == ["repo", "view", slug]:
                    output = "PUBLIC"
                elif args == ["api", f"repos/{slug}/git/matching-refs/tags/v{VERSION}"]:
                    output = "[]"
                elif args[:2] == ["api", "--paginate"]:
                    output = "42" if draft else ""
                elif args[:4] == ["api", "--method", "POST", f"repos/{slug}/releases"]:
                    self.assertFalse(draft)
                    self.assertIn("draft=true", args)
                    draft.update(draft=True, prerelease=False, assets=[], **dict(
                        arg.split("=", 1) for arg in args if arg.startswith(("body=", "tag_name=", "target_commitish="))))
                    output = "42"
                elif args == ["api", f"repos/{slug}/releases/42"]:
                    output = json.dumps(draft)
                elif args[:6] == ["release", "upload", "v" + VERSION, "--repo", slug, "--clobber"]:
                    paths = [Path(p) for p in args[6:]]
                    self.assertCountEqual([p.name for p in paths], [f"{APP}-{rid}.zip" for rid in RIDS])
                    draft["assets"] = [dict(name=p.name, state="uploaded", size=p.stat().st_size,
                                            digest="sha256:" + hashlib.sha256(p.read_bytes()).hexdigest()) for p in paths]
                    if bad_digest:
                        draft["assets"][0]["digest"] = "wrong"
                else:
                    self.assertEqual(args, ["release", "edit", "v" + VERSION, "--repo", slug,
                                            "--draft=false", "--prerelease=false", "--latest"])
                    draft["draft"] = False
            return subprocess.CompletedProcess(argv, 0, stdout=output.encode())

        publish = runpy.run_path(str(self.driver))["main"]
        with patch("subprocess.run", side_effect=fake_tool), patch("shutil.which", return_value="fake-gh"):
            publish([VERSION, "--package-only", "linux-x64"])
            self.assertEqual([call[0] for call in calls], ["dotnet"])
            self.assertIn("<Version>1.2.3</Version>", csproj.read_text())
            self.assertIn('version="1.2.3.0"', manifest.read_text())
            release = self.root / "artifacts/publish/releases" / ("v" + VERSION)
            with zipfile.ZipFile(release / "linux-x64" / (APP + "-linux-x64.zip")) as archive:
                self.assertCountEqual(json.loads(archive.read("simpleupdate.files.json")), [APP, config.name])
                self.assertEqual(json.loads(archive.read(config.name))["version"], VERSION)
            with self.assertRaisesRegex(ValueError, "incorrect draft asset"):
                publish([VERSION])
            self.assertTrue(draft["draft"])
            self.assertCountEqual(builds, ["linux-x64", *RIDS])
            builds.clear()
            bad_digest = False
            publish([VERSION, "--upload-only"])
            self.assertFalse(draft["draft"])
            self.assertEqual(builds, [])
            self.assertEqual(calls.count(("fake-gh", "api", "--method")), 1)


if __name__ == "__main__":
    unittest.main(buffer=True)
