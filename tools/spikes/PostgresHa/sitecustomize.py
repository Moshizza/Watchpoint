"""Gives Patroni a clock that is wrong by WP_SKEW seconds, as on a machine whose time service does not work."""
import os
import time

_skew = float(os.environ.get("WP_SKEW", "0"))
if _skew:
    _real = time.time
    time.time = lambda: _real() + _skew
