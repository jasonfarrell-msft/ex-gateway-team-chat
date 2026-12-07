"""Bundle canonical .NET UI/config at build time, also preserving them in sdists."""

from pathlib import Path
import shutil

from setuptools import setup
from setuptools.command.build_py import build_py
from setuptools.command.sdist import sdist

ROOT = Path(__file__).parent


def copy_assets(destination):
    destination.mkdir(parents=True, exist_ok=True)
    bundled = ROOT / "gateway_chat_api" / "_assets"
    canonical = ROOT.parent / "GatewayChat.Api"
    for name in ("index.html", "styles.css", "app.js", "appsettings.json"):
        source = bundled / name if bundled.exists() else (
            canonical / name if name == "appsettings.json" else canonical / "wwwroot" / name
        )
        shutil.copyfile(source, destination / name)


class Build(build_py):
    def run(self):
        super().run()
        copy_assets(Path(self.build_lib) / "gateway_chat_api" / "_assets")


class Source(sdist):
    def make_release_tree(self, base_dir, files):
        super().make_release_tree(base_dir, files)
        copy_assets(Path(base_dir) / "gateway_chat_api" / "_assets")


setup(cmdclass={"build_py": Build, "sdist": Source})
