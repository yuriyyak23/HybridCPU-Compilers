"""Synthetic source-read parser checks; never executed-Csc evidence."""
import hashlib
import json
from pathlib import Path
import tempfile
import unittest

import R1_01_CompileReadWitness as source_read


class CompileReadWitnessTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp(prefix="r1-01-source-read-"))
        self.source_root = self.root / "project"
        self.trace_dir = self.root / "trace"
        self.source_root.mkdir()
        self.trace_dir.mkdir()
        self.first = b"public sealed class Alpha { }\n"
        self.second = b"public sealed class Beta { int N; }\n"
        (self.source_root / "Alpha.cs").write_bytes(self.first)
        (self.source_root / "Beta.cs").write_bytes(self.second)
        self.expected = [
            {"relativePath": "Alpha.cs", "byteLength": len(self.first),
             "sha256": hashlib.sha256(self.first).hexdigest()},
            {"relativePath": "Beta.cs", "byteLength": len(self.second),
             "sha256": hashlib.sha256(self.second).hexdigest()},
        ]
        self.compile_paths = [
            str(self.source_root / "Alpha.cs"),
            str(self.source_root / "Beta.cs"),
        ]
        self.pid = 200
        self.exec_time = "1760000000.000000"
        self.exit_time = "1760000000.090000"
        self.rows = [
            '1760000000.001000 execve("/tmp/dotnet/dotnet", ["dotnet", "csc.dll"], 0) = 0',
            f'1760000000.010000 openat(AT_FDCWD, {json.dumps(self.compile_paths[0])}, O_RDONLY|O_CLOEXEC) = 4',
            f'1760000000.020000 read(4, {json.dumps(self.first[:12].decode())}, 4096) = 12',
            f'1760000000.021000 read(4, {json.dumps(self.first[12:].decode())}, 4096) = {len(self.first) - 12}',
            '1760000000.022000 read(4, "", 4096) = 0',
            '1760000000.023000 close(4)             = 0',
            '1760000000.024000 openat(AT_FDCWD, "/usr/lib/libfixture.so", O_RDONLY|O_CLOEXEC) = 4',
            '1760000000.025000 read(4, "ELF", 3) = 3',
            '1760000000.026000 close(4)             = 0',
            f'1760000000.030000 open({json.dumps(self.compile_paths[1])}, O_RDONLY|O_CLOEXEC) = 5',
            f'1760000000.040000 readv(5, [{{iov_base={json.dumps(self.second[:10].decode())}, iov_len=16}}, {{iov_base={json.dumps(self.second[10:].decode())}, iov_len=64}}], 2) = {len(self.second)}',
            '1760000000.041000 readv(5, [{iov_base="", iov_len=64}], 1) = 0',
            '1760000000.042000 close(5)             = 0',
            f'{self.exit_time} +++ exited with 0 +++',
        ]
        self.valid_rows = list(self.rows)
        self.write()

    def tearDown(self):
        import shutil
        shutil.rmtree(self.root)

    def write(self, rows=None):
        (self.trace_dir / f"trace.{self.pid}").write_text(
            "\n".join(self.rows if rows is None else rows) + "\n", encoding="utf-8")

    def check(self, **overrides):
        args = {
            "pid": self.pid,
            "exec_time": self.exec_time,
            "exit_time": self.exit_time,
            "source_root": str(self.source_root),
            "working_directory": str(self.source_root),
            "expected_sources": self.expected,
            "compile_paths": self.compile_paths,
            "os_execution_receipt_sha256": "a" * 64,
        }
        args.update(overrides)
        return source_read.proof(self.trace_dir, **args)

    def test_read_and_readv_bytes_are_reconstructed_for_same_pid(self):
        receipt = self.check()
        self.assertEqual(receipt["schema"], source_read.SCHEMA)
        self.assertEqual(receipt["pid"], self.pid)
        self.assertEqual(receipt["executionReceiptSha256"], "a" * 64)
        self.assertEqual(receipt["sourceCount"], 2)
        self.assertEqual(receipt["totalSourceBytes"], len(self.first) + len(self.second))
        self.assertEqual([row["relativePath"] for row in receipt["sources"]],
                         ["Alpha.cs", "Beta.cs"])
        self.assertEqual([row["completeReadSessions"] for row in receipt["sources"]], [1, 1])

    def test_sequential_pread64_reconstructs_exact_source_bytes(self):
        split = 12
        self.rows[2:6] = [
            f'1760000000.020000 pread64(4, {json.dumps(self.first[:split].decode())}, 4096, 0) = {split}',
            f'1760000000.021000 pread64(4, {json.dumps(self.first[split:].decode())}, 4096, {split}) = {len(self.first) - split}',
            f'1760000000.022000 pread64(4, "", 4096, {len(self.first)}) = 0',
            '1760000000.023000 close(4)             = 0',
        ]
        self.write()
        receipt = self.check()
        self.assertEqual(receipt["sources"][0]["sha256"], hashlib.sha256(self.first).hexdigest())
        self.assertEqual(receipt["sources"][0]["readCalls"], 3)

    def test_reads_on_verified_same_process_thread_are_bound(self):
        alpha_rows = [
            f'1760000000.010000 openat(AT_FDCWD, {json.dumps(self.compile_paths[0])}, O_RDONLY|O_CLOEXEC) = 4',
            f'1760000000.020000 read(4, {json.dumps(self.first[:12].decode())}, 4096) = 12',
            f'1760000000.021000 read(4, {json.dumps(self.first[12:].decode())}, 4096) = {len(self.first) - 12}',
            '1760000000.022000 read(4, "", 4096) = 0',
            '1760000000.023000 close(4) = 0',
        ]
        self.rows = [self.rows[0], *self.rows[6:]]
        self.rows.insert(1, '1760000000.005000 clone3({flags=CLONE_VM|CLONE_THREAD, child_tid=0x1, parent_tid=0x1, exit_signal=0, stack=0x1, stack_size=0x1, tls=0x1} => {parent_tid=[201]}, 88) = 201')
        self.write()
        (self.trace_dir / "trace.201").write_text("\n".join(alpha_rows) + "\n", encoding="utf-8")
        receipt = self.check()
        self.assertEqual(receipt["threadIds"], [200, 201])
        self.assertEqual(receipt["sources"][0]["completeReadSessions"], 1)

    def assert_thread_edge_outside_execution_window_cannot_contribute(self, edge_time, child_pid,
                                                                       child_read_start):
        # Keep the Csc leader's complete Beta read, but put the exact Alpha
        # source read only in a trace reached by a CLONE_THREAD edge outside
        # the pinned exec/exit interval. Such a TID is not part of this Csc
        # execution, even though its trace contains the pinned bytes.
        edge = (f'{edge_time} clone3({{flags=CLONE_VM|CLONE_THREAD, child_tid=0x1, '
                f'parent_tid=0x1, exit_signal=0, stack=0x1, stack_size=0x1, tls=0x1}} '
                f'=> {{parent_tid=[{child_pid}]}}, 88) = {child_pid}')
        self.rows = [self.rows[0], edge, *self.rows[9:13],
                     f'{self.exit_time} +++ exited with 0 +++']
        self.write()
        alpha_rows = [
            f'{child_read_start} openat(AT_FDCWD, {json.dumps(self.compile_paths[0])}, O_RDONLY|O_CLOEXEC) = 4',
            f'{child_read_start[:-1]}1 read(4, {json.dumps(self.first[:12].decode())}, 4096) = 12',
            f'{child_read_start[:-1]}2 read(4, {json.dumps(self.first[12:].decode())}, 4096) = {len(self.first) - 12}',
            f'{child_read_start[:-1]}3 read(4, "", 4096) = 0',
            f'{child_read_start[:-1]}4 close(4) = 0',
        ]
        (self.trace_dir / f"trace.{child_pid}").write_text(
            "\n".join(alpha_rows) + "\n", encoding="utf-8")
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_NOT_READ"):
            self.check()

    def test_pre_exec_clone_thread_cannot_contribute_source_reads(self):
        self.assert_thread_edge_outside_execution_window_cannot_contribute(
            "1759999999.999000", 203, "1760000000.010000")

    def test_post_exit_clone_thread_cannot_contribute_source_reads(self):
        self.assert_thread_edge_outside_execution_window_cannot_contribute(
            "1760000000.091000", 204, "1760000000.092000")

    def test_plain_fork_child_source_read_cannot_contribute(self):
        # A forked process is outside the Csc process/thread lineage. Even when
        # its trace contains the exact pinned source bytes, it must not satisfy
        # the leader's Compile-source read requirement.
        beta_rows = [
            f'1760000000.030000 open({json.dumps(self.compile_paths[1])}, O_RDONLY|O_CLOEXEC) = 5',
            f'1760000000.040000 readv(5, [{{iov_base={json.dumps(self.second[:10].decode())}, iov_len=16}}, {{iov_base={json.dumps(self.second[10:].decode())}, iov_len=64}}], 2) = {len(self.second)}',
            '1760000000.041000 readv(5, [{iov_base="", iov_len=64}], 1) = 0',
            '1760000000.042000 close(5) = 0',
        ]
        self.rows = [self.rows[0],
                     '1760000000.005000 fork() = 202',
                     *beta_rows,
                     f'{self.exit_time} +++ exited with 0 +++']
        self.write()
        child_alpha_rows = [
            f'1760000000.010000 openat(AT_FDCWD, {json.dumps(self.compile_paths[0])}, O_RDONLY|O_CLOEXEC) = 4',
            f'1760000000.020000 read(4, {json.dumps(self.first[:12].decode())}, 4096) = 12',
            f'1760000000.021000 read(4, {json.dumps(self.first[12:].decode())}, 4096) = {len(self.first) - 12}',
            '1760000000.022000 read(4, "", 4096) = 0',
            '1760000000.023000 close(4) = 0',
            f'{self.exit_time} +++ exited with 0 +++',
        ]
        (self.trace_dir / "trace.202").write_text("\n".join(child_alpha_rows) + "\n", encoding="utf-8")
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_NOT_READ"):
            self.check()

    def test_pread64_gap_and_overlap_refuse(self):
        split = 12
        rows = list(self.rows)
        rows[2:6] = [
            f'1760000000.020000 pread64(4, {json.dumps(self.first[:split].decode())}, 4096, 0) = {split}',
            f'1760000000.021000 pread64(4, {json.dumps(self.first[split:].decode())}, 4096, {split + 1}) = {len(self.first) - split}',
            f'1760000000.022000 pread64(4, "", 4096, {len(self.first) + 1}) = 0',
            '1760000000.023000 close(4) = 0',
        ]
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "PREAD64_OFFSET"):
            self.check()
        rows[3] = rows[3].replace(f", {split + 1})", f", {split - 1})")
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "PREAD64_OFFSET"):
            self.check()

    def test_pread64_length_eof_and_mixed_mode_refuse(self):
        split = 12
        rows = list(self.rows)
        rows[2:6] = [
            f'1760000000.020000 pread64(4, {json.dumps(self.first.decode())}, 1, 0) = {len(self.first)}',
            f'1760000000.022000 pread64(4, "", 4096, {len(self.first)}) = 0',
            '1760000000.023000 close(4) = 0',
            self.rows[6],
        ]
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "PREAD64_LENGTH"):
            self.check()
        rows[2] = f'1760000000.020000 pread64(4, {json.dumps(self.first.decode())}, 4096, 0) = {len(self.first)}'
        rows[3] = f'1760000000.022000 pread64(4, "", 4096, {len(self.first) - 1}) = 0'
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "PREAD64_OFFSET"):
            self.check()
        rows[3] = f'1760000000.022000 read(4, "", 4096) = 0'
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "MIXED_READ_MODES"):
            self.check()

    def test_mutated_source_bytes_refuse_even_with_same_length(self):
        mutated = self.first[:-2] + b"X\n"
        self.rows[2] = self.rows[2].replace(json.dumps(self.first[:12].decode()),
                                            json.dumps(mutated[:12].decode()))
        self.rows[3] = self.rows[3].replace(json.dumps(self.first[12:].decode()),
                                            json.dumps(mutated[12:].decode()))
        self.write()
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_SHA_MISMATCH"):
            self.check()

    def test_missing_source_and_wrong_compile_allowlist_refuse(self):
        beta_path_in_strace = json.dumps(self.compile_paths[1])
        self.rows = [row for row in self.rows if beta_path_in_strace not in row]
        self.write()
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_NOT_READ"):
            self.check()
        self.write()
        with self.assertRaisesRegex(source_read.Blocked, "COMPILE_ALLOWLIST_MISMATCH"):
            self.check(compile_paths=self.compile_paths + [str(self.source_root / "Extra.cs")])

    def test_unapproved_source_open_refuses(self):
        extra = self.source_root / "Extra.cs"
        extra.write_text("class Extra {}", encoding="utf-8")
        rows = list(self.rows)
        rows.insert(1, f'1760000000.005000 openat(AT_FDCWD, {json.dumps(str(extra))}, O_RDONLY|O_CLOEXEC) = 9')
        rows.insert(2, '1760000000.006000 close(9) = 0')
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "UNAPPROVED_SOURCE_OPEN"):
            self.check()

    def test_escaped_allowlisted_response_path_with_unsafe_open_flags_refuses(self):
        # A Windows path contains backslashes which are doubled in strace's
        # quoted spelling. Exercise the same escaping on POSIX with a legal
        # backslash-bearing directory name so raw substring checks cannot pass.
        escaped_root = self.root / r"escaped\source"
        escaped_root.mkdir(parents=True)
        response = escaped_root / "arguments.rsp"
        contents = b"/target:library Alpha.cs\n"
        response.write_bytes(contents)
        response_path = str(response)
        expected = [{
            "relativePath": "arguments.rsp",
            "byteLength": len(contents),
            "sha256": hashlib.sha256(contents).hexdigest(),
        }]
        rows = [
            f'1760000000.010000 openat(AT_FDCWD, {json.dumps(response_path)}, O_RDONLY|O_CLOEXEC) = 4',
            f'1760000000.020000 read(4, {json.dumps(contents.decode())}, 4096) = {len(contents)}',
            '1760000000.030000 read(4, "", 4096) = 0',
            '1760000000.031000 close(4) = 0',
            f'1760000000.040000 openat(AT_FDCWD, {json.dumps(response_path)}, O_WRONLY|O_CREAT|O_TRUNC|O_CLOEXEC, 0666) = 9',
            '1760000000.041000 write(9, "mutated", 7) = 7',
            '1760000000.042000 close(9) = 0',
            '1760000000.090000 +++ exited with 0 +++',
        ]
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "OPEN_FLAGS"):
            self.check(source_root=str(escaped_root), working_directory=str(escaped_root),
                       expected_sources=expected, compile_paths=[response_path])

    def test_only_approved_generated_cs_write_is_ignored(self):
        generated = self.source_root / "generated"
        generated.mkdir()
        output = generated / "Generated.g.cs"
        rows = list(self.rows)
        rows.insert(1, f'1760000000.005000 openat(AT_FDCWD, {json.dumps(str(output))}, O_WRONLY|O_CREAT|O_NOCTTY|O_CLOEXEC, 0666) = 9')
        rows.insert(2, '1760000000.006000 close(9)             = 0')
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "UNAPPROVED_SOURCE_OPEN"):
            self.check()
        receipt = self.check(generated_output_roots=[str(generated)])
        self.assertEqual(receipt["generatedOutputRoots"], [str(generated)])

    def test_read_loss_or_truncation_refuses(self):
        self.rows = [row for row in self.rows if "1760000000.021000 read(" not in row]
        self.write()
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_LENGTH_MISMATCH"):
            self.check()
        self.rows = list(self.rows)
        self.rows.insert(2, '1760000000.015000 read(4, "partial" <unfinished ...>')
        self.write()
        with self.assertRaisesRegex(source_read.Blocked, "SPLIT_SOURCE_SYSCALL"):
            self.check()

    def test_full_bytes_without_eof_pass_partial_close_and_nonzero_exit_refuse(self):
        self.rows.remove('1760000000.022000 read(4, "", 4096) = 0')
        self.write()
        receipt = self.check()
        self.assertEqual(receipt["sources"][0]["sha256"], hashlib.sha256(self.first).hexdigest())
        self.rows = list(self.valid_rows)
        self.rows.remove(f'1760000000.021000 read(4, {json.dumps(self.first[12:].decode())}, 4096) = {len(self.first) - 12}')
        self.rows.remove('1760000000.022000 read(4, "", 4096) = 0')
        self.write()
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_LENGTH_MISMATCH"):
            self.check()
        self.rows = list(self.valid_rows)
        self.rows.append(f'{self.exit_time} +++ exited with 1 +++')
        self.write()
        with self.assertRaisesRegex(source_read.Blocked, "MISSING_OR_BAD_CSC_EXIT"):
            self.check()

    def test_active_fd_reuse_alias_and_mmap_refuse(self):
        rows = list(self.rows)
        rows.insert(2, f'1760000000.015000 openat(AT_FDCWD, {json.dumps(self.compile_paths[1])}, O_RDONLY|O_CLOEXEC) = 4')
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "FD_REUSED_WHILE_OPEN"):
            self.check()
        rows = list(self.rows)
        rows.insert(2, '1760000000.015000 dup(4) = 7')
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_FD_ALIAS"):
            self.check()
        rows = list(self.rows)
        rows.insert(2, '1760000000.015000 mmap(NULL, 4096, PROT_READ, MAP_PRIVATE, 4, 0) = 0x1234')
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_MMAP_UNSUPPORTED"):
            self.check()

    def test_source_symlink_refuses(self):
        alias = self.source_root / "Alias.cs"
        try:
            alias.symlink_to(self.source_root / "Alpha.cs")
        except NotImplementedError:
            self.skipTest("source symlink creation is unsupported by this filesystem")
        except OSError as ex:
            if getattr(ex, "winerror", None) == 1314:
                self.skipTest("source symlink refusal requires the Windows symlink privilege")
            raise
        expected = list(self.expected) + [{
            "relativePath": "Alias.cs", "byteLength": len(self.first),
            "sha256": hashlib.sha256(self.first).hexdigest(),
        }]
        paths = self.compile_paths + [str(self.source_root / "Alias.cs")]
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_SYMLINK"):
            self.check(expected_sources=expected, compile_paths=paths)

    def test_missing_child_trace_refuses(self):
        (self.trace_dir / f"trace.{self.pid}").unlink()
        with self.assertRaisesRegex(source_read.Blocked, "THREAD_TRACE_TYPE_OR_BUDGET"):
            self.check()

    def test_trace_symlink_refuses(self):
        trace = self.trace_dir / f"trace.{self.pid}"
        trace.unlink()
        try:
            trace.symlink_to(self.root / "missing-trace")
        except NotImplementedError:
            self.skipTest("trace symlink creation is unsupported by this filesystem")
        except OSError as ex:
            if getattr(ex, "winerror", None) == 1314:
                self.skipTest("trace symlink refusal requires the Windows symlink privilege")
            raise
        with self.assertRaisesRegex(source_read.Blocked, "TRACE_TYPE"):
            self.check()

    def test_source_fd_unsupported_seek_and_readv_loss_refuse(self):
        rows = list(self.rows)
        rows.insert(2, "1760000000.015000 lseek(4, 0, SEEK_SET) = 0")
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_FD_OPERATION_UNSUPPORTED"):
            self.check()
        rows = list(self.rows)
        rows[10] = '1760000000.040000 readv(5, [{iov_base="broken", iov_len=1}], 1) = 6'
        self.write(rows)
        with self.assertRaisesRegex(source_read.Blocked, "READV_LENGTH"):
            self.check()

    def test_nonregular_expected_source_and_trace_truncation_refuse(self):
        directory = self.source_root / "Directory.cs"
        directory.mkdir()
        expected = [{
            "relativePath": "Directory.cs",
            "byteLength": len(self.first),
            "sha256": hashlib.sha256(self.first).hexdigest(),
        }]
        with self.assertRaisesRegex(source_read.Blocked, "SOURCE_TYPE"):
            self.check(expected_sources=expected, compile_paths=[str(directory)])
        self.write(list(self.rows) + ["truncated syscall"])
        with self.assertRaisesRegex(source_read.Blocked, "TRACE_TRUNCATION"):
            self.check()

    def test_fd_reuse_after_exact_close_is_unambiguous(self):
        receipt = self.check()
        self.assertEqual([row["completeReadSessions"] for row in receipt["sources"]], [1, 1])


if __name__ == "__main__":
    unittest.main()
