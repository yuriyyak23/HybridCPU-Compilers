"""Bounded same-Csc-PID source-byte read witness (unqualified software evidence).

This parser consumes a strace per-process file and reconstructs source bytes
solely from successful read/readv/sequential-pread64 syscall buffers. It never opens source bytes
for hashing after the observed execution. Expected compile paths and pre-run
length/SHA pins must be supplied by the caller and must equal the ordered
compile-path list derived from the task/response-file witness. A successful
close is accepted after either an observed EOF or exactly the complete pinned
length and digest; Roslyn may close a source stream after reading its known
length without issuing a separate zero-byte read.
"""
import ast
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import tempfile

SCHEMA = "hybridcpu.hardwarebridge.r1-01-source-compile-read/v1"
MAX_SOURCES = 1024
MAX_SOURCE_BYTES = 8 * 1024 * 1024
MAX_TOTAL_SOURCE_BYTES = 64 * 1024 * 1024
MAX_TRACE_BYTES = 256 * 1024 * 1024
MAX_TRACE_LINES = 200000
MAX_TOTAL_TRACE_LINES = 1000000
MAX_READ_CALLS_PER_SOURCE = 4096
MAX_SOURCE_SESSIONS = 8192

LINE = re.compile(r"^(\d{10,12}\.\d{6}) (.*)$")
C_QUOTED = r'"(?:\\.|[^"\\])*"'
OPENAT_ANY = re.compile(r"^openat\(AT_FDCWD, (" + C_QUOTED + r"), ([A-Z0-9_|]+)(?:, [0-9]+)?\) = ([0-9]+)$")
OPEN_ANY = re.compile(r"^open\((" + C_QUOTED + r"), ([A-Z0-9_|]+)(?:, [0-9]+)?\) = ([0-9]+)$")
OPENAT_PATH = re.compile(r"^openat\(AT_FDCWD, (" + C_QUOTED + r"),")
OPEN_PATH = re.compile(r"^open\((" + C_QUOTED + r"),")
WRITE_OPENAT = re.compile(r"^openat\(AT_FDCWD, (" + C_QUOTED + r"), ([A-Z0-9_|]+)(?:, [0-9]+)?\) = ([0-9]+)$")
READ = re.compile(r"^read\(([0-9]+), (" + C_QUOTED + r"), ([0-9]+)\) = ([0-9]+)$")
PREAD64 = re.compile(r"^pread64\(([0-9]+), (" + C_QUOTED + r"), ([0-9]+), ([0-9]+)\) = ([0-9]+)$")
READV = re.compile(r"^readv\(([0-9]+), \[(.*)\], ([0-9]+)\) = ([0-9]+)$")
IOVEC = re.compile(r'\{iov_base=(' + C_QUOTED + r'|NULL), iov_len=([0-9]+)\}')
CLOSE = re.compile(r"^close\(([0-9]+)\)\s+=\s+0$")
EXIT = re.compile(r"^\+\+\+ exited with ([0-9]+) \+\+\+$")
THREAD_CLONE3 = re.compile(
    r"^clone3\(\{flags=([A-Z0-9_|]+),.*\} => \{parent_tid=\[[0-9]+\]\}, [0-9]+\) = ([0-9]+)$")
FD_ALIAS = re.compile(r"^(?:dup|dup2|dup3|fcntl)\(([0-9]+)(?:,|\))")
MMAP = re.compile(r"^mmap\(.*?, ([0-9]+), ([A-Z_|]+), ([A-Z_|]+), ([0-9]+),")
SHA256 = re.compile(r"^[0-9a-f]{64}$")
ALLOWED_OPEN_FLAGS = frozenset({"O_RDONLY", "O_CLOEXEC", "O_LARGEFILE", "O_NOCTTY"})
ALLOWED_GENERATED_OUTPUT_FLAGS = frozenset({"O_WRONLY", "O_CREAT", "O_TRUNC", "O_EXCL",
                                             "O_CLOEXEC", "O_LARGEFILE", "O_NOCTTY"})


class Blocked(ValueError):
    """The trace does not prove complete exact source bytes."""


def refuse(code):
    raise Blocked("R1_01_SOURCE_READ_" + code)


def _decode_c_string(value):
    try:
        raw = ast.literal_eval("b" + value)
    except (ValueError, SyntaxError):
        refuse("C_STRING")
    if not isinstance(raw, bytes):
        refuse("C_STRING")
    try:
        return raw.decode("utf-8", errors="strict")
    except UnicodeError:
        refuse("PATH_ENCODING")


def _decode_read_bytes(value):
    try:
        raw = ast.literal_eval("b" + value)
    except (ValueError, SyntaxError):
        refuse("READ_BUFFER")
    if not isinstance(raw, bytes):
        refuse("READ_BUFFER")
    return raw


def _parse_iovec_buffers(raw):
    buffers = []
    position = 0
    while position < len(raw):
        while position < len(raw) and raw[position] in " ,":
            position += 1
        if position == len(raw):
            break
        match = IOVEC.match(raw, position)
        if match is None:
            refuse("READV_GRAMMAR")
        encoded, capacity = match.groups()
        data = b"" if encoded == "NULL" else _decode_read_bytes(encoded)
        if len(data) > int(capacity):
            refuse("READV_LENGTH")
        buffers.append((data, int(capacity)))
        position = match.end()
    if not buffers:
        refuse("READV_EMPTY")
    return buffers


def _clean_directory(path, *, require_temp_child=False):
    candidate = Path(path)
    if not candidate.is_absolute() or ".." in candidate.parts:
        refuse("ROOT_PATH")
    for item in (candidate, *candidate.parents):
        try:
            mode = item.lstat().st_mode
        except OSError:
            refuse("ROOT_MISSING")
        if item.is_symlink():
            refuse("ROOT_SYMLINK")
    if not candidate.is_dir():
        refuse("ROOT_TYPE")
    if require_temp_child:
        temp = Path(tempfile.gettempdir())
        if not candidate.is_relative_to(temp) or candidate == temp:
            refuse("ROOT_OUTSIDE_TEMP")
    return candidate


def _source_path(root, relative):
    if not isinstance(relative, str) or not relative or "\x00" in relative:
        refuse("SOURCE_RELATIVE_PATH")
    pure = PurePosixPath(relative.replace("\\", "/"))
    if pure.is_absolute() or any(part in ("", ".", "..") for part in pure.parts):
        refuse("SOURCE_RELATIVE_PATH")
    candidate = root.joinpath(*pure.parts)
    normalized = Path(os.path.normpath(str(candidate)))
    if normalized != candidate or not normalized.is_relative_to(root):
        refuse("SOURCE_PATH_ESCAPE")
    for item in (normalized, *normalized.parents):
        try:
            mode = item.lstat().st_mode
        except OSError:
            refuse("SOURCE_MISSING")
        if item.is_symlink():
            refuse("SOURCE_SYMLINK")
    if not normalized.is_file():
        refuse("SOURCE_TYPE")
    return normalized


def _validate_expected(root, expected_sources, compile_paths):
    if not isinstance(expected_sources, list) or not expected_sources or len(expected_sources) > MAX_SOURCES:
        refuse("SOURCE_COUNT")
    if not isinstance(compile_paths, list) or not compile_paths:
        refuse("COMPILE_PATHS")
    expected = []
    total_pinned = 0
    for row in expected_sources:
        if not isinstance(row, dict):
            refuse("SOURCE_ROW")
        relative = row.get("relativePath")
        length = row.get("byteLength")
        digest = row.get("sha256")
        if not isinstance(length, int) or isinstance(length, bool) or length <= 0 or length > MAX_SOURCE_BYTES:
            refuse("SOURCE_LENGTH")
        if not isinstance(digest, str) or not SHA256.fullmatch(digest):
            refuse("SOURCE_SHA")
        path = _source_path(root, relative)
        total_pinned += length
        if total_pinned > MAX_TOTAL_SOURCE_BYTES:
            refuse("SOURCE_BYTE_BUDGET")
        expected.append((str(path), relative.replace("\\", "/"), length, digest))
    paths = [row[0] for row in expected]
    if len(set(paths)) != len(paths):
        refuse("DUPLICATE_EXPECTED_SOURCE")
    if any(not isinstance(path, str) or not Path(path).is_absolute() for path in compile_paths):
        refuse("NONABSOLUTE_COMPILE_PATH")
    normalized_compile_paths = [os.path.normpath(path) for path in compile_paths]
    if normalized_compile_paths != paths:
        refuse("COMPILE_ALLOWLIST_MISMATCH")
    return {path: {"relativePath": relative, "byteLength": length, "sha256": digest,
                   "sessions": []}
            for path, relative, length, digest in expected}


def _resolve_open_path(raw_path, cwd):
    if not isinstance(raw_path, str) or not raw_path or "\x00" in raw_path:
        refuse("OPEN_PATH")
    if Path(raw_path).is_absolute():
        candidate = Path(raw_path)
    else:
        candidate = cwd / raw_path
    normalized = Path(os.path.normpath(str(candidate)))
    if not normalized.is_absolute():
        refuse("OPEN_PATH")
    return normalized


def _parse_open(call, cwd):
    match = OPENAT_ANY.fullmatch(call)
    if match is None:
        match = OPEN_ANY.fullmatch(call)
    if match is None:
        return None
    quoted_path, flags, fd = match.groups()
    path = _resolve_open_path(_decode_c_string(quoted_path), cwd)
    flag_set = set(flags.split("|"))
    read_only = flag_set.issubset(ALLOWED_OPEN_FLAGS) and "O_RDONLY" in flag_set
    return str(path), int(fd), read_only


def _decoded_open_target(call, cwd):
    """Resolve an open's quoted path even when its flags fail the strict grammar."""
    match = OPENAT_PATH.match(call)
    if match is None:
        match = OPEN_PATH.match(call)
    if match is None:
        return None
    return str(_resolve_open_path(_decode_c_string(match.group(1)), cwd))


def _parse_approved_generated_write(call, cwd, output_roots):
    match = WRITE_OPENAT.fullmatch(call)
    if match is None:
        return False
    quoted_path, raw_flags, _ = match.groups()
    flags = set(raw_flags.split("|"))
    if ("O_WRONLY" not in flags or "O_RDONLY" in flags or "O_RDWR" in flags or
            not flags.issubset(ALLOWED_GENERATED_OUTPUT_FLAGS)):
        return False
    path = _resolve_open_path(_decode_c_string(quoted_path), cwd)
    if path.suffix.lower() != ".cs":
        return False
    return any(path != root and path.is_relative_to(root) for root in output_roots)


def _thread_children(call):
    """Return a child TID only for a fully parsed CLONE_THREAD operation."""
    if not call.startswith(("clone3(", "clone(")):
        return None
    if "CLONE_THREAD" not in call:
        return None
    if call.startswith("clone3("):
        match = THREAD_CLONE3.fullmatch(call)
        if match is None:
            refuse("THREAD_CLONE3_GRAMMAR")
        flags, child_tid = match.groups()
        if "CLONE_THREAD" not in flags.split("|"):
            refuse("THREAD_CLONE3_FLAGS")
        return int(child_tid)
    match = re.fullmatch(r"clone\(.*flags=([A-Z0-9_|]+)(?:,|\)).*\) = ([0-9]+)", call)
    if match is None:
        refuse("THREAD_CLONE_GRAMMAR")
    flags, child_tid = match.groups()
    if "CLONE_THREAD" not in flags.split("|"):
        refuse("THREAD_CLONE_FLAGS")
    return int(child_tid)


def _same_process_thread_ids(trace_root, leader_pid, exec_time, exit_time):
    """Follow only verified CLONE_THREAD edges rooted at the Csc leader PID."""
    tids = {leader_pid}
    pending = [leader_pid]
    total_bytes = 0
    total_lines = 0
    while pending:
        tid = pending.pop()
        path = trace_root / ("trace." + str(tid))
        try:
            if path.is_symlink() or not path.is_file():
                refuse("THREAD_TRACE_TYPE_OR_BUDGET")
            total_bytes += path.stat().st_size
            if path.stat().st_size > MAX_TRACE_BYTES or total_bytes > MAX_TRACE_BYTES:
                refuse("THREAD_TRACE_TYPE_OR_BUDGET")
            lines = path.read_text(encoding="utf-8", errors="strict").splitlines()
        except (OSError, UnicodeError):
            refuse("THREAD_TRACE_UNAVAILABLE")
        if len(lines) > MAX_TRACE_LINES:
            refuse("THREAD_TRACE_LINE_BUDGET")
        total_lines += len(lines)
        if total_lines > MAX_TOTAL_TRACE_LINES:
            refuse("TOTAL_TRACE_LINE_BUDGET")
        for line in lines:
            parsed = LINE.fullmatch(line)
            if parsed is None:
                refuse("THREAD_TRACE_TRUNCATION")
            stamp, call = parsed.groups()
            if stamp <= exec_time or stamp > exit_time:
                continue
            child = _thread_children(call)
            if child is None:
                continue
            if child <= 0 or child == tid:
                refuse("THREAD_TID_INVALID")
            if child not in tids:
                tids.add(child)
                pending.append(child)
                if len(tids) > 1024:
                    refuse("THREAD_TID_BUDGET")
    return sorted(tids)


def _read_result(call, fd):
    match = READ.fullmatch(call)
    if match is not None:
        read_fd, encoded, requested, returned = match.groups()
        if int(read_fd) != fd:
            return None
        data = _decode_read_bytes(encoded)
        requested_count = int(requested)
        returned_count = int(returned)
        if returned_count != len(data) or returned_count > requested_count:
            refuse("READ_LENGTH")
        return data, returned_count, "sequential", None
    match = READV.fullmatch(call)
    if match is not None:
        read_fd, raw_iovecs, count, returned = match.groups()
        if int(read_fd) != fd:
            return None
        vectors = _parse_iovec_buffers(raw_iovecs)
        if int(count) != len(vectors):
            refuse("READV_COUNT")
        data = b"".join(vector[0] for vector in vectors)
        returned_count = int(returned)
        if returned_count != len(data) or returned_count > sum(vector[1] for vector in vectors):
            refuse("READV_LENGTH")
        return data, returned_count, "sequential", None
    match = PREAD64.fullmatch(call)
    if match is not None:
        read_fd, encoded, requested, offset, returned = match.groups()
        if int(read_fd) != fd:
            return None
        data = _decode_read_bytes(encoded)
        requested_count = int(requested)
        returned_count = int(returned)
        requested_offset = int(offset)
        if returned_count != len(data) or returned_count > requested_count:
            refuse("PREAD64_LENGTH")
        return data, returned_count, "pread64", requested_offset
    if call.startswith((f"read({fd},", f"readv({fd},", f"pread64({fd},")):
        refuse("READ_TRUNCATED_OR_FAILED")
    return None


def _append_read(session, data, returned_count, mode, offset):
    if session["eof"]:
        refuse("READ_AFTER_EOF")
    if session["readMode"] not in (None, mode):
        refuse("MIXED_READ_MODES")
    session["readMode"] = mode
    if mode == "pread64" and offset != session["readOffset"]:
        refuse("PREAD64_OFFSET")
    session["readCalls"] += 1
    if session["readCalls"] > MAX_READ_CALLS_PER_SOURCE:
        refuse("READ_CALL_BUDGET")
    if returned_count == 0:
        if data:
            refuse("EOF_WITH_DATA")
        session["eof"] = True
        return
    if not data:
        refuse("EMPTY_NON_EOF_READ")
    session["bytes"].extend(data)
    if mode == "pread64":
        session["readOffset"] += returned_count
    if len(session["bytes"]) > session["expectedByteLength"] or len(session["bytes"]) > MAX_SOURCE_BYTES:
        refuse("SOURCE_READ_OVERSIZE")


def _close_session(session):
    data = bytes(session["bytes"])
    if len(data) != session["expectedByteLength"]:
        refuse("SOURCE_LENGTH_MISMATCH")
    digest = hashlib.sha256(data).hexdigest()
    if digest != session["expectedSha256"]:
        refuse("SOURCE_SHA_MISMATCH")
    session["closed"] = True
    session["observedSha256"] = digest


def proof(trace_dir, *, pid, exec_time, exit_time, source_root, working_directory, expected_sources,
          compile_paths, os_execution_receipt_sha256, generated_output_roots=None):
    """Reconstruct exact Csc source bytes from one PID's strace read buffers.

    expected_sources is ordered and has rows {relativePath, byteLength, sha256}.
    compile_paths is the ordered absolute Csc Compile path sequence reconstructed
    from the accepted task/response observation. The two sequences must match.
    No source bytes are read from disk by this function.
    """
    if not isinstance(pid, int) or isinstance(pid, bool) or pid <= 0:
        refuse("PID")
    if (not isinstance(os_execution_receipt_sha256, str) or
            not SHA256.fullmatch(os_execution_receipt_sha256)):
        refuse("EXECUTION_RECEIPT_SHA")
    if not isinstance(exec_time, str) or not isinstance(exit_time, str) or exec_time >= exit_time:
        refuse("EXECUTION_WINDOW")
    root = _clean_directory(source_root, require_temp_child=True)
    cwd = _clean_directory(working_directory, require_temp_child=True)
    allowed = _validate_expected(root, expected_sources, compile_paths)
    output_roots = []
    for output_root in generated_output_roots or []:
        clean_output_root = _clean_directory(output_root, require_temp_child=True)
        if any(Path(path).is_relative_to(clean_output_root) for path in allowed):
            refuse("GENERATED_OUTPUT_OVERLAPS_COMPILE_SOURCE")
        output_roots.append(clean_output_root)
    trace_root = _clean_directory(trace_dir, require_temp_child=True)
    thread_ids = _same_process_thread_ids(trace_root, pid, exec_time, exit_time)
    thread_events = []
    trace_file_rows = []
    total_trace_bytes = 0
    total_trace_lines = 0
    for tid in thread_ids:
        trace_path = trace_root / ("trace." + str(tid))
        try:
            if trace_path.is_symlink() or not trace_path.is_file():
                refuse("THREAD_TRACE_TYPE")
            trace_bytes = trace_path.stat().st_size
            total_trace_bytes += trace_bytes
            if trace_bytes <= 0 or total_trace_bytes > MAX_TRACE_BYTES:
                refuse("TRACE_BYTE_BUDGET")
            raw_lines = trace_path.read_text(encoding="utf-8", errors="strict").splitlines()
        except UnicodeError:
            refuse("TRACE_ENCODING")
        if len(raw_lines) > MAX_TRACE_LINES:
            refuse("TRACE_LINE_BUDGET")
        total_trace_lines += len(raw_lines)
        if total_trace_lines > MAX_TOTAL_TRACE_LINES:
            refuse("TOTAL_TRACE_LINE_BUDGET")
        trace_file_rows.append({"path": trace_path.name, "byteLength": trace_bytes,
                                "sha256": hashlib.sha256(trace_path.read_bytes()).hexdigest()})
        for line_index, line in enumerate(raw_lines):
            parsed = LINE.fullmatch(line)
            if parsed is None:
                refuse("TRACE_TRUNCATION")
            thread_events.append((parsed.group(1), tid, line_index, line))
    thread_events.sort(key=lambda row: (row[0], row[1], row[2]))

    sessions = []
    active_by_fd = {}
    session_count = 0
    exit_rows = []
    for stamp, tid, _, line in thread_events:
        call = LINE.fullmatch(line).group(2)
        if stamp <= exec_time or stamp > exit_time:
            continue
        if "<unfinished ...>" in call or call.startswith("<..."):
            if (any(path in call for path in allowed) or ".cs" in call.lower() or
                    any(re.search(r"\b" + str(fd) + r"\s*,", call) for fd in active_by_fd)):
                refuse("SPLIT_SOURCE_SYSCALL")
            continue
        exit_match = EXIT.fullmatch(call)
        if exit_match is not None:
            if tid == pid:
                exit_rows.append((stamp, int(exit_match.group(1))))
            continue

        opened = None
        if call.startswith(("openat(", "open(")):
            try:
                opened = _parse_open(call, cwd)
            except Blocked:
                target = _decoded_open_target(call, cwd)
                if target in allowed:
                    raise
            if opened is not None:
                path, fd, read_only = opened
                if path in allowed:
                    if not read_only:
                        refuse("OPEN_FLAGS")
                    if fd in active_by_fd:
                        refuse("FD_REUSED_WHILE_OPEN")
                    session_count += 1
                    if session_count > MAX_SOURCE_SESSIONS:
                        refuse("SOURCE_SESSION_BUDGET")
                    pin = allowed[path]
                    session = {
                        "path": path, "fd": fd, "openTime": stamp, "closeTime": None,
                        "lastEventStamp": stamp, "lastEventTid": tid,
                        "expectedByteLength": pin["byteLength"], "expectedSha256": pin["sha256"],
                        "bytes": bytearray(), "eof": False, "closed": False,
                        "readCalls": 0, "readMode": None, "readOffset": 0,
                        "observedSha256": None,
                    }
                    active_by_fd[fd] = session
                    sessions.append(session)
                    continue
                if (call.startswith("openat(") and not read_only and
                        _parse_approved_generated_write(call, cwd, output_roots)):
                    continue
                if path.lower().endswith(".cs"):
                    refuse("UNAPPROVED_SOURCE_OPEN")
                continue
            if call.startswith("openat(") and _parse_approved_generated_write(call, cwd, output_roots):
                continue
            if any(path in call for path in allowed) or ".cs" in call.lower():
                refuse("AMBIGUOUS_SOURCE_OPEN")
            continue

        alias = FD_ALIAS.match(call)
        if alias and int(alias.group(1)) in active_by_fd:
            refuse("SOURCE_FD_ALIAS")
        mmap_match = MMAP.match(call)
        if mmap_match and int(mmap_match.group(4)) in active_by_fd:
            refuse("SOURCE_MMAP_UNSUPPORTED")

        for fd, session in list(active_by_fd.items()):
            result = _read_result(call, fd)
            if result is not None:
                if session["lastEventStamp"] == stamp and session["lastEventTid"] != tid:
                    refuse("AMBIGUOUS_THREAD_SYSCALL_ORDER")
                _append_read(session, *result)
                session["lastEventStamp"] = stamp
                session["lastEventTid"] = tid
                continue
            close_match = CLOSE.fullmatch(call) if call.startswith("close(") else None
            if close_match is not None and int(close_match.group(1)) == fd:
                if session["lastEventStamp"] == stamp and session["lastEventTid"] != tid:
                    refuse("AMBIGUOUS_THREAD_SYSCALL_ORDER")
                _close_session(session)
                session["closeTime"] = stamp
                allowed[session["path"]]["sessions"].append(session)
                del active_by_fd[fd]
                continue
            if call.startswith(("close(", "lseek(", "read", "pread", "readv", "preadv", "mmap")):
                fd_match = re.match(r"^(?:close|lseek|read|pread64|readv|preadv|preadv2|mmap)\(([0-9]+)", call)
                if fd_match is not None and int(fd_match.group(1)) == fd:
                    refuse("SOURCE_FD_OPERATION_UNSUPPORTED")

    if exit_rows != [(exit_time, 0)]:
        refuse("MISSING_OR_BAD_CSC_EXIT")
    if active_by_fd:
        refuse("UNCLOSED_SOURCE_FD")
    for path, row in allowed.items():
        if not row["sessions"]:
            refuse("SOURCE_NOT_READ")
        for session in row["sessions"]:
            if not session["closed"] or session["observedSha256"] != row["sha256"]:
                refuse("SOURCE_SESSION_INCOMPLETE")

    result_rows = []
    for path, row in allowed.items():
        result_rows.append({
            "path": path,
            "relativePath": row["relativePath"],
            "byteLength": row["byteLength"],
            "sha256": row["sha256"],
            "completeReadSessions": len(row["sessions"]),
            "readCalls": sum(session["readCalls"] for session in row["sessions"]),
            "firstOpenTime": min(session["openTime"] for session in row["sessions"]),
            "lastCloseTime": max(session["closeTime"] for session in row["sessions"]),
        })
    return {
        "schema": SCHEMA,
        "disposition": "unqualified-software-observation",
        "pid": pid,
        "executionReceiptSha256": os_execution_receipt_sha256,
        "sourceRoot": str(root),
        "generatedOutputRoots": [str(path) for path in output_roots],
        "executionWindow": {"execTime": exec_time, "exitTime": exit_time},
        "threadIds": thread_ids,
        "traceFiles": trace_file_rows,
        "sourceCount": len(result_rows),
        "totalSourceBytes": sum(row["byteLength"] for row in result_rows),
        "sources": result_rows,
    }
