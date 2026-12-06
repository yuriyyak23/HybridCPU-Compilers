#!/usr/bin/env python3
"""Opt-in experimental bwrap boundary probe. Not production/qualification evidence."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path


NOT_RUN = 77


def sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def proc_state(pid: int) -> str:
    try:
        text = Path(f"/proc/{pid}/stat").read_text(encoding="ascii")
        return text[text.rfind(")") + 2:].split()[0]
    except (FileNotFoundError, ProcessLookupError, PermissionError):
        return "gone"


def cleanup_or_quarantine(stage: Path, quarantine: Path, *, remove=None, move=None) -> str:
    """Synthetic disposition model; does not call or represent a production runner."""
    remove = remove or shutil.rmtree
    move = move or os.replace
    try:
        remove(stage)
        return "Cleaned"
    except OSError:
        try:
            move(stage, quarantine)
            return "Quarantined"
        except OSError:
            return "NotRun"


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--run", action="store_true", help="required explicit opt-in")
    parser.add_argument("--evidence", type=Path, help="new evidence JSON path outside source tree")
    args = parser.parse_args()
    if not args.run:
        print("NotRun: pass --run to opt in")
        return NOT_RUN
    if not args.evidence:
        print("NotRun: --evidence is required")
        return NOT_RUN
    if not os.path.exists("/proc/self/ns/net") or not Path("/proc/self/stat").exists():
        print("NotRun: Linux procfs required")
        return NOT_RUN
    bwrap_name = shutil.which("bwrap")
    python = shutil.which("python3")
    if not bwrap_name or not python:
        print("NotRun: bwrap and python3 are required")
        return NOT_RUN
    bwrap = Path(bwrap_name).resolve()
    version = subprocess.run([str(bwrap), "--version"], capture_output=True, text=True, timeout=5)
    if version.returncode != 0:
        print("NotRun: bwrap --version failed")
        return NOT_RUN
    args.evidence = args.evidence.resolve()
    script_dir = Path(__file__).resolve().parent
    if args.evidence.is_relative_to(script_dir):
        print("NotRun: evidence must be outside the source fixture directory")
        return NOT_RUN
    if args.evidence.exists():
        print("NotRun: evidence path must be new")
        return NOT_RUN
    args.evidence.parent.mkdir(parents=True, exist_ok=True)

    run_id = str(uuid.uuid4())
    fixture_path = Path(__file__).resolve()
    evidence = {
        "schema": "hybridcpu.hardwarebridge.host-isolation-experiment/v1",
        "runId": run_id,
        "startedUtc": datetime.now(timezone.utc).isoformat(),
        "classification": "ExperimentalUnqualified",
        "productionAdmission": "NotEstablished",
        "cleanupQuarantine": "NotRun",
        "syntheticCleanupNegativeTests": "NotRun",
        "fixture": {"path": str(fixture_path), "sha256": sha256(fixture_path)},
        "python": {"path": str(Path(python).resolve()), "version": sys.version.split()[0]},
        "networkProbeTarget": "198.51.100.1:9 (documentation-only address; no real service expected)",
        "bwrap": {"path": str(bwrap), "sha256": sha256(bwrap), "version": version.stdout.strip()},
        "checks": [],
    }
    try:
        with tempfile.TemporaryDirectory(prefix="cw-hb-isolation-") as temp:
            base = Path(temp)
            workspace = base / "workspace"
            workspace.mkdir(mode=0o700)
            sentinel = base / "synthetic-secret-sentinel"
            sentinel.write_text("SYNTHETIC-ONLY-" + run_id, encoding="ascii")
            outside_write = base / "outside-write-probe"
            host_netns = os.readlink("/proc/self/ns/net")
            common = [str(bwrap), "--die-with-parent", "--unshare-net",
                      "--unshare-user", "--uid", "0", "--gid", "0",
                      "--ro-bind", "/usr", "/usr", "--ro-bind", "/lib", "/lib",
                      "--ro-bind", "/lib64", "/lib64", "--proc", "/proc", "--dev", "/dev",
                      "--bind", str(workspace), "/workspace", "--chdir", "/workspace",
                      "--setenv", "PATH", "/usr/bin:/bin", "--"]
            preflight = subprocess.run(common + ["/usr/bin/python3", "-c", "print('ready')"],
                                       capture_output=True, text=True, timeout=10)
            if preflight.returncode != 0 or preflight.stdout.strip() != "ready":
                evidence["preflight"] = {"status": "NotRun", "exitCode": preflight.returncode,
                                         "stderr": preflight.stderr[-2000:]}
                print("NotRun: bwrap namespace/root preflight unavailable")
                return NOT_RUN
            evidence["preflight"] = {"status": "Passed", "exitCode": preflight.returncode}

            probe = r'''import errno,json,os,socket,sys
from pathlib import Path
secret,outside,hostns=sys.argv[1:]
checks=[]
Path('/workspace/allowed.txt').write_text('inside')
checks.append({'id':'workspace-write','passed':Path('/workspace/allowed.txt').read_text()=='inside'})
try: Path(secret).read_bytes(); read_ok=False
except OSError: read_ok=True
checks.append({'id':'synthetic-secret-denied','passed':read_ok})
try: Path(outside).write_text('escape'); write_ok=False
except OSError: write_ok=True
checks.append({'id':'out-of-root-write-denied','passed':write_ok})
netns=os.readlink('/proc/self/ns/net')
s=socket.socket(socket.AF_INET,socket.SOCK_STREAM); s.settimeout(1)
try: rc=s.connect_ex(('198.51.100.1',9))
except OSError as e: rc=e.errno or -1
finally: s.close()
checks.append({'id':'network-namespace-distinct','passed':netns!=hostns,'observed':netns})
checks.append({'id':'network-connect-denied','passed':rc!=0,'connectResult':rc})
print(json.dumps({'checks':checks}))
'''
            result = subprocess.run(common + ["/usr/bin/python3", "-c", probe,
                                                str(sentinel), str(outside_write), host_netns],
                                     capture_output=True, text=True, timeout=10)
            if result.returncode != 0:
                evidence["checks"].append({"id": "boundary-probe", "passed": False,
                                           "exitCode": result.returncode, "stderr": result.stderr[-2000:]})
            else:
                evidence["checks"].extend(json.loads(result.stdout)["checks"])

            # Spawn one synthetic sleeper inside bwrap, record its host-visible PID,
            # then exercise the same whole-process-group kill used by a timeout runner.
            pid_file = "/workspace/descendant.pid"
            sleeper = "import time; time.sleep(60)"
            parent = ("import pathlib,subprocess,sys,time; "
                      f"p=subprocess.Popen([sys.executable,'-c',{sleeper!r}],stdin=subprocess.DEVNULL,"
                      "stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL); "
                      f"pathlib.Path({pid_file!r}).write_text(str(p.pid)); time.sleep(60)")
            proc = subprocess.Popen(common + ["/usr/bin/python3", "-c", parent],
                                    stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                                    text=True, start_new_session=True)
            child_pid = None
            deadline = time.monotonic() + 5
            while time.monotonic() < deadline:
                try:
                    child_pid = int((workspace / "descendant.pid").read_text())
                    break
                except (FileNotFoundError, ValueError):
                    if proc.poll() is not None:
                        break
                    time.sleep(0.05)
            if child_pid is None:
                proc.kill()
                proc.wait(timeout=3)
                evidence["checks"].append({"id": "descendant-timeout-cleanup", "passed": False,
                                           "reason": "descendant pid not observed"})
            else:
                # Let the bounded fixture run briefly, then simulate the host
                # timeout firing and terminating its complete process group.
                time.sleep(0.25)
                os.killpg(proc.pid, signal.SIGKILL)
                try:
                    proc.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    proc.kill(); proc.wait(timeout=3)
                deadline = time.monotonic() + 3
                state = proc_state(child_pid)
                while state not in ("gone", "Z") and time.monotonic() < deadline:
                    time.sleep(0.05); state = proc_state(child_pid)
                cleanup_after_failure = False
                if state not in ("gone", "Z"):
                    # The child is synthetic and its PID came from our own fixture;
                    # force-clean it before returning a failed timeout result.
                    os.kill(child_pid, signal.SIGKILL)
                    cleanup_after_failure = True
                    deadline = time.monotonic() + 2
                    state = proc_state(child_pid)
                    while state not in ("gone", "Z") and time.monotonic() < deadline:
                        time.sleep(0.05); state = proc_state(child_pid)
                evidence["checks"].append({"id": "descendant-timeout-cleanup",
                                           "passed": state in ("gone", "Z") and not cleanup_after_failure,
                                           "childPid": child_pid, "finalProcState": state,
                                           "timeoutSeconds": 0.25,
                                           "termination": "host process-group kill after simulated timeout",
                                           "forceCleanupUsed": cleanup_after_failure})
            evidence["sandboxConfig"] = {"networkNamespace": True, "isolatedUserNamespace": True,
                                         "readOnlySystemRoots": ["/usr", "/lib", "/lib64"],
                                         "writableBind": "/workspace only", "externalPath": str(outside_write)}

            # Synthetic cleanup disposition checks. The injected failures exercise
            # this fixture's fail-closed reporting model only, not a production
            # host runner or its cleanup/quarantine implementation.
            cleanup_stage = base / "cleanup-stage"
            cleanup_stage.mkdir()
            (cleanup_stage / "synthetic-output.txt").write_text("synthetic-only", encoding="ascii")
            quarantine = base / "cleanup-quarantine"

            def deny_remove(_path: Path) -> None:
                raise PermissionError("injected synthetic cleanup failure")

            disposition = cleanup_or_quarantine(cleanup_stage, quarantine, remove=deny_remove)
            evidence["checks"].append({
                "id": "cleanup-failure-quarantines",
                "passed": disposition == "Quarantined" and not cleanup_stage.exists() and
                          (quarantine / "synthetic-output.txt").is_file(),
                "disposition": disposition,
                "injected": "remove-denied",
                "syntheticOnly": True,
            })

            retained_stage = base / "cleanup-and-quarantine-failure-stage"
            retained_stage.mkdir()
            retained_marker = retained_stage / "synthetic-output.txt"
            retained_marker.write_text("retain-for-diagnosis", encoding="ascii")
            retained_quarantine = base / "cleanup-and-quarantine-failure-quarantine"

            def deny_move(_source: Path, _destination: Path) -> None:
                raise PermissionError("injected synthetic quarantine failure")

            disposition = cleanup_or_quarantine(retained_stage, retained_quarantine,
                                                remove=deny_remove, move=deny_move)
            evidence["checks"].append({
                "id": "cleanup-and-quarantine-failure-refuses",
                "passed": disposition == "NotRun" and retained_marker.read_text(encoding="ascii") ==
                          "retain-for-diagnosis" and not retained_quarantine.exists(),
                "disposition": disposition,
                "injected": ["remove-denied", "quarantine-denied"],
                "retainedEvidence": retained_marker.exists(),
                "syntheticOnly": True,
            })
            evidence["syntheticCleanupNegativeTests"] = "Exercised"

            # Cancellation-specific descendant-tree check. A parent spawns a
            # child, which spawns a grandchild; SIGTERM is sent to the complete
            # host process group to model a host cancellation request.
            child_pid_file = "/workspace/cancel-child.pid"
            grandchild_pid_file = "/workspace/cancel-grandchild.pid"
            grandchild = "import time; time.sleep(60)"
            child = ("import pathlib,subprocess,sys,time; "
                     f"p=subprocess.Popen([sys.executable,'-c',{grandchild!r}]); "
                     f"pathlib.Path({grandchild_pid_file!r}).write_text(str(p.pid)); time.sleep(60)")
            cancel_parent = ("import pathlib,subprocess,sys,time; "
                             f"p=subprocess.Popen([sys.executable,'-c',{child!r},{grandchild_pid_file!r}],"
                             "stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL); "
                             f"pathlib.Path({child_pid_file!r}).write_text(str(p.pid)); time.sleep(60)")
            cancel_proc = subprocess.Popen(common + ["/usr/bin/python3", "-c", cancel_parent],
                                           stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                                           text=True, start_new_session=True)
            child_pid = grandchild_pid = None
            deadline = time.monotonic() + 5
            child_file = workspace / "cancel-child.pid"
            grandchild_file = workspace / "cancel-grandchild.pid"
            while time.monotonic() < deadline:
                try:
                    child_pid = int(child_file.read_text())
                    grandchild_pid = int(grandchild_file.read_text())
                    break
                except (FileNotFoundError, ValueError):
                    if cancel_proc.poll() is not None:
                        break
                    time.sleep(0.05)
            if child_pid is None or grandchild_pid is None:
                try:
                    os.killpg(cancel_proc.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                cancel_proc.wait(timeout=3)
                evidence["checks"].append({"id": "cancel-descendant-tree-termination",
                                           "passed": False,
                                           "reason": "child/grandchild PID not observed",
                                           "syntheticOnly": True})
            else:
                try:
                    os.killpg(cancel_proc.pid, signal.SIGTERM)
                except ProcessLookupError:
                    pass
                try:
                    cancel_proc.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    pass
                deadline = time.monotonic() + 3
                states = {"parent": proc_state(cancel_proc.pid),
                          "child": proc_state(child_pid),
                          "grandchild": proc_state(grandchild_pid)}
                while any(state not in ("gone", "Z") for state in states.values()) and time.monotonic() < deadline:
                    time.sleep(0.05)
                    states = {"parent": proc_state(cancel_proc.pid),
                              "child": proc_state(child_pid),
                              "grandchild": proc_state(grandchild_pid)}
                escalation = any(state not in ("gone", "Z") for state in states.values())
                if escalation:
                    try:
                        os.killpg(cancel_proc.pid, signal.SIGKILL)
                    except ProcessLookupError:
                        pass
                    try:
                        cancel_proc.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        pass
                    deadline = time.monotonic() + 2
                    while any(proc_state(pid) not in ("gone", "Z")
                              for pid in (cancel_proc.pid, child_pid, grandchild_pid)) and time.monotonic() < deadline:
                        time.sleep(0.05)
                final_states = {"parent": proc_state(cancel_proc.pid),
                                "child": proc_state(child_pid),
                                "grandchild": proc_state(grandchild_pid)}
                evidence["checks"].append({"id": "cancel-descendant-tree-termination",
                                           "passed": not escalation and all(state in ("gone", "Z")
                                                                            for state in final_states.values()),
                                           "pids": {"parent": cancel_proc.pid, "child": child_pid,
                                                    "grandchild": grandchild_pid},
                                           "finalProcStates": final_states,
                                           "cancellation": "SIGTERM to host process group",
                                           "forcedEscalation": escalation,
                                           "syntheticOnly": True})
    except subprocess.TimeoutExpired as exc:
        evidence["checks"].append({"id": "outer-timeout", "passed": False, "error": str(exc)})
    except Exception as exc:  # evidence should preserve a test failure, not hide it
        evidence["checks"].append({"id": "fixture-error", "passed": False,
                                   "error": type(exc).__name__ + ": " + str(exc)})

    evidence["finishedUtc"] = datetime.now(timezone.utc).isoformat()
    evidence["result"] = "Passed" if evidence["checks"] and all(c.get("passed") for c in evidence["checks"]) else "Failed"
    args.evidence.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"runId": run_id, "result": evidence["result"], "evidence": str(args.evidence),
                      "checks": evidence["checks"]}, indent=2))
    return 0 if evidence["result"] == "Passed" else 1


if __name__ == "__main__":
    raise SystemExit(main())
