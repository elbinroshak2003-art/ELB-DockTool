#!/usr/bin/env python3
"""Run the real PaDEL-Descriptor engine through PaDELPy for one SMILES."""
import base64
import json
import math
import shutil
import struct
import subprocess
import sys


def fail(code: str, message: str, exit_code: int = 2) -> None:
    print(json.dumps({"code": code, "error": message}, ensure_ascii=False))
    raise SystemExit(exit_code)


if sys.version_info[0] != 3 or sys.version_info < (3, 10):
    fail("PYTHON_TOO_OLD", "PaDELPy 0.1.17 requires Python 3.10 or newer (64-bit).")
if struct.calcsize("P") * 8 != 64:
    fail("PYTHON_32BIT", "Select a 64-bit Python interpreter for PaDEL-Descriptor.")

if len(sys.argv) != 2:
    fail("ARGUMENT_ERROR", "Expected one base64-encoded canonical SMILES argument.")

java = shutil.which("java")
if not java:
    fail("JAVA_MISSING", "Java 8 or newer was not found on PATH. Install a Java runtime and restart ELB DockTool.")

try:
    version_check = subprocess.run(
        [java, "-version"], capture_output=True, text=True, timeout=10, check=False
    )
    java_text = (version_check.stderr or version_check.stdout).strip()
    if version_check.returncode != 0:
        fail("JAVA_MISSING", "Java was found but could not run: " + java_text)
    match = __import__("re").search(r'version\s+"?([0-9.]+)', java_text, __import__("re").I)
    if match:
        parts = [int(x) for x in match.group(1).split(".") if x.isdigit()]
        major = parts[1] if parts and parts[0] == 1 and len(parts) > 1 else (parts[0] if parts else 0)
        if major < 8:
            fail("JAVA_TOO_OLD", "PaDEL requires Java 8 or newer. Detected: " + java_text)
except Exception as exc:
    fail("JAVA_MISSING", f"Java runtime check failed: {exc}")

try:
    from padelpy import from_smiles
except Exception as exc:
    fail("PADELPY_MISSING", f"PaDELPy is not installed in this Python environment: {exc}")

try:
    encoded = sys.argv[1].encode("ascii")
    smiles = base64.b64decode(encoded, validate=True).decode("utf-8").strip()
    if not smiles:
        fail("EMPTY_SMILES", "The supplied SMILES string is empty.")

    descriptors = from_smiles(
        smiles,
        descriptors=True,
        fingerprints=False,
        threads=1,
    )
    if not descriptors:
        fail("NO_DESCRIPTORS", "PaDEL completed but returned no descriptors.", 1)

    clean = {}
    for key, value in descriptors.items():
        if isinstance(value, float) and not math.isfinite(value):
            clean[str(key)] = "N/A"
        elif isinstance(value, (str, int, float, bool)):
            clean[str(key)] = value

    if not clean:
        fail("NO_NUMERIC_DESCRIPTORS", "PaDEL returned no scalar descriptor values.", 1)

    print(json.dumps(clean, ensure_ascii=False, separators=(",", ":")))
except SystemExit:
    raise
except Exception as exc:
    fail("PADEL_CALCULATION_FAILED", repr(exc), 1)
