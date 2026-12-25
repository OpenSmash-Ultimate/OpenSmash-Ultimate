"""For the tests: tools/linux and tools/mac each have a toolchain.py. One a test left loaded was given to the next that asked for the other."""
import contextlib
import os
import sys

TOOLS = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "tools")
NAMES = ("toolchain", "build_linux", "build_mac")


@contextlib.contextmanager
def toolchain_of(system):
    """While it lasts "import toolchain" loads `system`'s ("linux" or "mac"); then what was loaded before, and sys.path, are back."""
    kept, path = {n: sys.modules.pop(n) for n in NAMES if n in sys.modules}, list(sys.path)
    sys.path.insert(0, os.path.join(TOOLS, system))
    try:
        yield
    finally:
        for n in NAMES:
            sys.modules.pop(n, None)
        sys.modules.update(kept)
        sys.path[:] = path
