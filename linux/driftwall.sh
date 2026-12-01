#!/bin/sh
# Driftwall launcher. Uses the system Python so the distro's PyGObject/WebKitGTK are found.
HERE="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
PY="${DRIFTWALL_PYTHON:-/usr/bin/python3}"
[ -x "$PY" ] || PY=python3
export PYTHONPATH="$HERE${PYTHONPATH:+:$PYTHONPATH}"
exec "$PY" -m driftwall "$@"
