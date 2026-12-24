"""Validates every profile in profiles/ against the schema, then proves the anti-cheat safety rules actually reject bad profiles.
Needs `pip install jsonschema`.   python schemas/test_schema.py
"""
import copy
import json
import sys
from pathlib import Path

from jsonschema import Draft202012Validator

ROOT = Path(__file__).resolve().parent.parent
schema = json.loads((ROOT / "schemas/game-profile.v1.schema.json").read_text(encoding="utf-8"))
Draft202012Validator.check_schema(schema)
v = Draft202012Validator(schema)
failures = 0


def check(name, ok, detail=""):
    global failures
    print(f"{'PASS' if ok else 'FAIL'}  {name}{('  ' + detail) if detail and not ok else ''}")
    failures += 0 if ok else 1


profiles = {p.stem: json.loads(p.read_text(encoding="utf-8")) for p in sorted((ROOT / "profiles").glob("*.json"))}
for name, prof in profiles.items():
    errs = list(v.iter_errors(prof))
    check(f"profile '{name}' validates", not errs, "; ".join(f"{list(e.path)}: {e.message[:120]}" for e in errs[:3]))

base = profiles["ue-generic"]


def rejected(name, mutate):
    p = copy.deepcopy(base)
    mutate(p)
    check(name + " is rejected", bool(list(v.iter_errors(p))))


def accepted(name, mutate):
    p = copy.deepcopy(base)
    mutate(p)
    errs = list(v.iter_errors(p))
    check(name + " is accepted", not errs, "; ".join(e.message[:120] for e in errs[:2]))


def tier1(p):
    p["allowedTiers"] = [1, 2]
    p["benchmark"]["kind"] = "scripted-map"
    p["presets"] = [{"id": "low", "label": "Low", "values": {}}]


accepted("no anti-cheat + tier 1 with scripted benchmark", tier1)
rejected("EAC + tier 1", lambda p: (tier1(p), p["antiCheat"].update(kind="eac")))
rejected("unknown anti-cheat + tier 1", lambda p: (tier1(p), p["antiCheat"].update(kind="unknown")))
rejected("anti-cheat + install-dir write", lambda p: (p["antiCheat"].update(kind="eac"), p["config"]["files"][0].update(writeLocation="install-dir")))
rejected("tier 3 without a vision block", lambda p: p.update(allowedTiers=[2, 3]))
rejected("tier 1 with a manual-play benchmark", lambda p: (tier1(p), p["benchmark"].update(kind="manual-play")))
accepted("anti-cheat + tier 2 only", lambda p: p["antiCheat"].update(kind="eac"))

sys.exit(1 if failures else 0)
