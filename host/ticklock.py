"""The lock that keeps a deploy and a tick apart (CB-499).

Every launchd tick (warden run-once, medic check, pool_usage run-once) takes a
SHARED, non-blocking flock on <dir>/deploy.lock for its whole run, and skips
the cycle when it cannot get it. host/deploy.py takes the EXCLUSIVE lock for
the checkout and the shim install. So a tick that is already running holds a
deploy off, and a tick that starts mid-deploy skips instead of running half-old,
half-new code. flock locks die with their process, so a crash never wedges it.
No fcntl (Windows): the lock is a no-op there, and nothing runs ticks there.
"""
import contextlib
import os

try:
    import fcntl
except ImportError:  # pragma: no cover  (Windows only)
    fcntl = None

LOCK_NAME = "deploy.lock"


def _open(d):
    os.makedirs(d, exist_ok=True)
    return open(os.path.join(d, LOCK_NAME), "a")


def try_lock(d, exclusive=False):
    """An open, locked file object, or None when someone holds a conflicting lock."""
    f = _open(d)
    if fcntl is None:  # pragma: no cover
        return f
    try:
        fcntl.flock(f, (fcntl.LOCK_EX if exclusive else fcntl.LOCK_SH) | fcntl.LOCK_NB)
    except OSError:
        f.close()
        return None
    return f


def release(f):
    if fcntl is not None:  # pragma: no branch
        fcntl.flock(f, fcntl.LOCK_UN)
    f.close()


@contextlib.contextmanager
def tick(d):
    """Yields True when the tick may run, False when a deploy holds the lock."""
    f = try_lock(d)
    try:
        yield f is not None
    finally:
        if f is not None:
            release(f)
