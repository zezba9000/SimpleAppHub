"""Register SimpleAppHub with the publisher in the sibling SimpleUpdate checkout."""

import importlib.util
from pathlib import Path
import subprocess
import sys


def main(args):
    root = Path(__file__).resolve().parents[1]
    path = root.parent / "SimpleUpdate" / "tools" / "publish.py"
    if not path.is_file():
        raise FileNotFoundError(f"Expected the SimpleUpdate publisher at {path}")
    spec = importlib.util.spec_from_file_location("simpleupdate_publish", path)
    publisher = importlib.util.module_from_spec(spec)
    sys.dont_write_bytecode = True  # Import without modifying the sibling checkout.
    spec.loader.exec_module(publisher)
    publisher.TARGETS["SimpleAppHub"] = publisher.COMMON
    publisher.main("SimpleAppHub", root, args)


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f"Publish failed: {error}")
