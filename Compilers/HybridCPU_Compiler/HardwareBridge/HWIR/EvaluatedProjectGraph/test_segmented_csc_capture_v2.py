"""Transport-only regression fixtures. These do NOT simulate a real Csc execution."""
import copy
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import sys
import tempfile
import time
import unittest
import uuid

sys.path.insert(0, str(Path(__file__).parent))
import segmented_csc_capture_v2 as c


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def jsonwrite(path, obj):
    Path(path).write_bytes(c.canonical(obj))


def remove_readonly_fixture_file(function, path, error):
    # Git for Windows marks loose objects read-only. Change the attribute only
    # during fixture teardown, after the no-write assertions have finished.
    if function is not os.unlink or not isinstance(error, PermissionError):
        raise error
    attributes = os.lstat(path).st_file_attributes
    if not attributes & stat.FILE_ATTRIBUTE_READONLY or attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise error
    os.chmod(path, stat.S_IWRITE)
    function(path)


class ClosureTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="hb-int-02-fixture-"))
        self.golden = self.tmp / "golden"
        self.copy = self.tmp / "isolated"
        self.generator = self.copy / "generated"
        for d in (self.golden, self.generator):
            d.mkdir(parents=True)
        self.original = self.golden / "A.cs"
        self.source = self.copy / "A.cs"
        self.original.write_bytes(b"#if FEATURE\npublic class A {}\n#endif\n")
        self.source.write_bytes(self.original.read_bytes())
        self.project = self.golden / "P.csproj"
        self.project.write_bytes(b"<Project/>")
        self.reference = self.copy / "ref.dll"
        self.reference.write_bytes(b"metadata-only PE fixture, not real PE")
        self.embedded = self.copy / "embedded.cs"
        self.embedded.write_bytes(b"// embedded source fixture; file role only")
        self.compiler = self.copy / "csc.dll"
        self.compiler.write_bytes(b"test transport pin only, not csc executable")
        self.generated = self.generator / "Gen.cs"
        self.generated.write_bytes(b"// fixture generator output, NOT runtime execution")
        self.graph_path = self.tmp / "graph.json"
        self.observation_path = self.tmp / "observation.json"
        self.graph = {"schema": c.GRAPH_SCHEMA, "root": str(self.project), "nodes": [{
            "id": "P|Configuration=Debug", "project": str(self.project), "compileFiles": [str(self.original)],
            "globalProperties": {"Configuration": "Debug"}, "projectAssets": None}]}
        self.observation = {"schema": c.OBS_SCHEMA, "graphSha256": "", "projects": [{
            "nodeId": "P|Configuration=Debug", "role": "primary", "workingDirectory": str(self.copy),
            "compiler": {"path": str(self.compiler), "sha256": digest(self.compiler)},
            "projectSha256": digest(self.project),
            "filePins": [{"kind": "reference", "path": str(self.reference), "sha256": digest(self.reference)},
                         {"kind": "embedded", "path": str(self.embedded), "sha256": digest(self.embedded)}],
            "argv": [], "argvSha256": "", "sources": [{"path": str(self.source),
                "logicalPath": "project/A.cs", "sha256": digest(self.source), "origin": "evaluated", "originalPath": str(self.original)}],
            "generatorSources": [{"path": str(self.generated), "logicalPath": "generated/Gen.cs", "sha256": digest(self.generated)}]}]}
        self.observation["projects"][0]["argv"] = [
            "/target:library", "/langversion:preview", "/define:FEATURE", "/nullable:enable",
            "/checked-", "/debug-", "/out:obj/P.dll", "/generatedfilesout:" + str(self.generator),
            "/reference:" + str(self.reference), "/embed:" + str(self.embedded), str(self.source)]
        self.save()

    def tearDown(self):
        if os.name == "nt":
            shutil.rmtree(self.tmp, onexc=remove_readonly_fixture_file)
        else:
            shutil.rmtree(self.tmp)

    def save(self):
        jsonwrite(self.graph_path, self.graph)
        self.observation["graphSha256"] = digest(self.graph_path)
        for p in self.observation["projects"]:
            p["argvSha256"] = c.sha(c.canonical(p["argv"]))
        jsonwrite(self.observation_path, self.observation)

    def out(self):
        return str(Path(tempfile.gettempdir()) / ("hb-int-02-result-" + uuid.uuid4().hex))

    def run_capture(self, after_copy=None):
        output = self.out()
        value = c.capture(str(self.graph_path), str(self.observation_path), str(self.golden), output, after_copy=after_copy)
        self.assertEqual(c.verify(output), value)
        self.addCleanup(lambda: shutil.rmtree(output, ignore_errors=True))
        return output, value

    def recompute(self, base, change):
        index_path = Path(base) / "index.json"
        index = json.loads(index_path.read_bytes())
        change(index)
        index["closureRootSha256"] = c.sha(c.canonical({k:v for k,v in index.items() if k != "closureRootSha256"}))
        jsonwrite(index_path, index)

    def test_positive_capture_and_byte_replay(self):
        base, root = self.run_capture()
        index = json.loads((Path(base)/"index.json").read_bytes())
        self.assertEqual(index["disposition"], "unqualified-software-observation")
        self.assertEqual(len(index["commands"]), 1)
        self.assertTrue(any(x["kind"] == "generator-source" for x in index["entries"]))
        self.assertTrue(all(x["role"] == "metadata-only" for x in index["entries"] if x["kind"] == "reference"))
        self.assertEqual(digest(self.original), digest(self.source))
        print("HB-INT-02 fixture-only closureRootSha256=" + root + " indexSha256=" + digest(Path(base) / "index.json"))

    def test_debug_release_and_changed_option(self):
        _, debug = self.run_capture()
        p = self.observation["projects"][0]
        p["argv"][2] = "/define:RELEASE"
        jsonwrite(self.observation_path, self.observation)  # stale argvSha256 must fail
        with self.assertRaisesRegex(ValueError, "changed Csc option"):
            c.capture(str(self.graph_path), str(self.observation_path), str(self.golden), self.out())
        self.save()
        _, release = self.run_capture()
        self.assertNotEqual(debug, release)

    def test_mutated_golden_during_capture(self):
        with self.assertRaisesRegex(ValueError, "Golden source mutated"):
            c.capture(str(self.graph_path), str(self.observation_path), str(self.golden), self.out(),
                      after_copy=lambda: self.original.write_bytes(b"mutated"))

    def test_copied_source_or_reference_mutation(self):
        self.source.write_bytes(b"mutated")
        with self.assertRaisesRegex(ValueError, "changed/stale"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))
        self.source.write_bytes(self.original.read_bytes())
        self.reference.write_bytes(b"changed reference")
        with self.assertRaisesRegex(ValueError, "changed/stale"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))

    def test_missing_generator_output(self):
        self.generated.unlink()
        with self.assertRaisesRegex(ValueError, "missing/extra emitted"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))

    def test_unqualified_metadata_cannot_be_promoted(self):
        base, _ = self.run_capture()
        self.recompute(base, lambda index: next(x for x in index["entries"] if x["kind"] == "reference").update(role="owned-body"))
        with self.assertRaisesRegex(ValueError, "metadata promoted"):
            c.verify(base)

    def test_chunk_missing_reordered_and_traversal(self):
        base, _ = self.run_capture()
        chunk = next(Path(base).glob("chunk-*.bin"))
        chunk.unlink()
        with self.assertRaises(ValueError):
            c.verify(base)
        base2, _ = self.run_capture()
        self.recompute(base2, lambda i: i["entries"][0]["chunks"][0].update(name="chunk-99999999.bin"))
        with self.assertRaisesRegex(ValueError, "chunk"):
            c.verify(base2)
        base3, _ = self.run_capture()
        self.recompute(base3, lambda i: i["entries"][0].update(logicalPath="../escape"))
        with self.assertRaisesRegex(ValueError, "logical path"):
            c.verify(base3)

    def test_duplicate_identity_and_row_reorder(self):
        base, _ = self.run_capture()
        self.recompute(base, lambda i: i["entries"].append(copy.deepcopy(i["entries"][0])))
        with self.assertRaisesRegex(ValueError, "duplicate/reordered"):
            c.verify(base)
        base2, _ = self.run_capture()
        self.recompute(base2, lambda i: i["entries"].reverse())
        with self.assertRaisesRegex(ValueError, "duplicate/reordered"):
            c.verify(base2)

    def test_symlink_source_refused(self):
        real = self.copy / "Real.cs"
        self.source.rename(real)
        try:
            self.source.symlink_to(real)
        except (OSError, NotImplementedError):
            self.skipTest("symlinks unavailable")
        with self.assertRaisesRegex(ValueError, "symlink"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))

    def test_compiler_path_parent_segments_are_checked_before_collapse(self):
        sdk = self.copy / "Sdk"
        targets = sdk / "targets"
        analyzers = sdk / "analyzers"
        targets.mkdir(parents=True)
        analyzers.mkdir()
        leaf = analyzers / "Analyzer.dll"
        leaf.write_bytes(b"analyzer fixture")
        raw = str(sdk / "targets" / ".." / "analyzers" / "Analyzer.dll")
        self.assertEqual(c.compiler_input_path(raw, str(self.copy)), leaf)
        with self.assertRaisesRegex(ValueError, "escapes its root"):
            c.compiler_input_path(str(Path(os.path.splitdrive(str(self.copy))[0] + os.sep) / ".." / "Analyzer.dll"), str(self.copy))

    @unittest.skipUnless(os.name == "nt", "Windows path grammar")
    def test_compiler_path_windows_cwd_and_malformed_roots(self):
        sdk = self.copy / "Sdk"
        targets = sdk / "targets"
        analyzers = sdk / "analyzers"
        targets.mkdir(parents=True)
        analyzers.mkdir()
        leaf = analyzers / "Analyzer.dll"
        leaf.write_bytes(b"analyzer fixture")
        forward_cwd = str(self.copy).replace("\\", "/")
        self.assertEqual(c.compiler_input_path("Sdk/targets/../analyzers/Analyzer.dll", forward_cwd), leaf)
        for raw in ("C:relative.dll", "\\rooted.dll", "\\\\server\\..\\share\\x.dll",
                    "\\\\?\\C:\\x.dll", "\\\\.\\C:\\x.dll", "C:\\dir\\stream:ads.dll"):
            with self.subTest(path=raw), self.assertRaises(ValueError):
                c.compiler_input_path(raw, str(self.copy))

    @unittest.skipUnless(os.name != "nt", "POSIX path grammar")
    def test_compiler_path_rejects_double_root_prefix(self):
        with self.assertRaisesRegex(ValueError, "double-root"):
            c.compiler_input_path("//tmp/input.cs", "/tmp")

    def test_compiler_path_refuses_link_before_parent_collapse(self):
        real = self.copy / "real-directory"
        real.mkdir()
        link = self.copy / "link-directory"
        try:
            link.symlink_to(real, target_is_directory=True)
        except (OSError, NotImplementedError):
            self.skipTest("directory symlinks unavailable")
        with self.assertRaisesRegex(ValueError, "symlink/reparse"):
            c.compiler_input_path(str(link / ".." / "A.cs"), str(self.copy))

    @unittest.skipUnless(os.name == "nt", "Windows junction/reparse test")
    def test_compiler_path_refuses_junction_before_parent_collapse(self):
        import subprocess
        real = self.copy / "real-junction-target"
        real.mkdir()
        junction = self.copy / "junction-component"
        result = subprocess.run(["cmd.exe", "/d", "/c", "mklink", "/J",
                                 str(junction), str(real)], capture_output=True, text=True)
        if result.returncode != 0 or not junction.exists():
            self.skipTest("junction creation unavailable: " + result.stdout[-160:])
        with self.assertRaisesRegex(ValueError, "symlink/reparse"):
            c.compiler_input_path(str(junction / ".." / "A.cs"), str(self.copy))

    def test_wrong_compiler_pin(self):
        self.observation["projects"][0]["compiler"]["sha256"] = "0" * 64
        self.save()
        with self.assertRaisesRegex(ValueError, "changed/stale"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))

    def test_timeout_and_keyboard_cancellation_retain_partial_output(self):
        deadline_output = self.out()
        self.addCleanup(lambda: shutil.rmtree(deadline_output, ignore_errors=True))
        with self.assertRaisesRegex(ValueError, "capture timeout"):
            c.capture(str(self.graph_path), str(self.observation_path), str(self.golden),
                      deadline_output, after_copy=lambda: time.sleep(0.025), timeout_seconds=0.001)
        self.assertFalse((Path(deadline_output) / "index.json").exists())
        cancel_output = self.out()
        self.addCleanup(lambda: shutil.rmtree(cancel_output, ignore_errors=True))
        def interrupt():
            raise KeyboardInterrupt()
        with self.assertRaises(KeyboardInterrupt):
            c.capture(str(self.graph_path), str(self.observation_path), str(self.golden),
                      cancel_output, after_copy=interrupt)
        self.assertFalse((Path(cancel_output) / "index.json").exists())

    def test_unclassified_file_switch_is_blocked(self):
        self.observation["projects"][0]["argv"].insert(5, "/mysteryinput:" + str(self.source))
        self.save()
        with self.assertRaisesRegex(ValueError, "unsupported/unclassified Csc argument"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))

    def test_skipanalyzers_flag_is_classified_as_a_scalar_switch(self):
        argv = ["/skipanalyzers+", *self.observation["projects"][0]["argv"]]
        sources, artifacts, generator_dir = c.command_files(argv, self.copy)
        self.assertEqual(sources, [str(self.source)])
        self.assertEqual(generator_dir, str(self.generator))
        self.assertFalse(any(kind == "analyzer" for kind, _ in artifacts))

    def test_index_csc_argv_mutation(self):
        base, _ = self.run_capture()
        self.recompute(base, lambda i: i["commands"][0]["argv"].append("/checked+"))
        with self.assertRaisesRegex(ValueError, "changed Csc option in segmented index"):
            c.verify(base)

    def test_index_unknown_input_kind_is_refused_even_with_fresh_root(self):
        base, _ = self.run_capture()
        def mutate(index):
            metadata = next(row for row in index["entries"] if row["kind"] == "reference")
            metadata["kind"] = "unknown-input"
            index["entries"].sort(key=lambda row: (row["nodeId"], row["kind"], row["logicalPath"]))
        self.recompute(base, mutate)
        with self.assertRaisesRegex(ValueError, "unknown input kind"):
            c.verify(base)

    def test_missing_primary_or_unknown_project_role_is_refused(self):
        for role in ("metadata-only", "unrecognized"):
            with self.subTest(role=role):
                base, _ = self.run_capture()
                self.recompute(base, lambda index: index["commands"][0].__setitem__("projectRole", role))
                with self.assertRaisesRegex(ValueError, "invalid primary/project roles"):
                    c.verify(base)

    def test_graph_root_must_be_in_the_graph(self):
        other = self.golden / "Other.csproj"
        other.write_bytes(b"<Project/>")
        self.graph["root"] = str(other)
        self.save()
        with self.assertRaisesRegex(ValueError, "graph root project is missing"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))

    def test_optional_graph_verification_binds_root_role_and_properties(self):
        second_node = copy.deepcopy(self.graph["nodes"][0])
        second_node["id"] = "P|Configuration=Release"
        second_node["globalProperties"]["Configuration"] = "Release"
        second_observation = copy.deepcopy(self.observation["projects"][0])
        second_observation["nodeId"] = second_node["id"]
        self.graph["nodes"].append(second_node)
        self.observation["projects"].append(second_observation)
        self.save()
        base, root = self.run_capture()
        self.assertEqual(c.verify(base, graph_path=str(self.graph_path)), root)

        def reclassify(index):
            command = next(row for row in index["commands"] if row["nodeId"] == second_node["id"])
            command["projectRole"] = "metadata-only"
            for row in index["entries"]:
                if row["nodeId"] == second_node["id"]:
                    row["role"] = "metadata-only"
        self.recompute(base, reclassify)
        c.verify(base)  # Without the graph, the original root is not encoded in this index.
        with self.assertRaisesRegex(ValueError, "root role or global properties differ"):
            c.verify(base, graph_path=str(self.graph_path))

    def test_optional_graph_verification_rejects_stale_graph_and_properties(self):
        base, _ = self.run_capture()
        self.recompute(base, lambda index: index["commands"][0]["globalProperties"].__setitem__("Configuration", "Release"))
        with self.assertRaisesRegex(ValueError, "root role or global properties differ"):
            c.verify(base, graph_path=str(self.graph_path))
        self.graph["nodes"][0]["globalProperties"]["Configuration"] = "Release"
        jsonwrite(self.graph_path, self.graph)
        with self.assertRaisesRegex(ValueError, "graph differs from captured graph SHA-256"):
            c.verify(base, graph_path=str(self.graph_path))

    def test_1001_sources_bounded_index(self):
        p = self.observation["projects"][0]
        for index in range(1000):
            original = self.golden / ("F%04d.cs" % index)
            source = self.copy / original.name
            original.write_bytes(("// file %d\n" % index).encode())
            source.write_bytes(original.read_bytes())
            self.graph["nodes"][0]["compileFiles"].append(str(original))
            p["argv"].append(str(source))
            p["sources"].append({"path": str(source), "logicalPath": "project/"+source.name,
                                 "origin": "evaluated", "originalPath": str(original), "sha256": digest(source)})
        self.save()
        base, _ = self.run_capture()
        index = json.loads((Path(base)/"index.json").read_bytes())
        self.assertEqual(len([r for r in index["entries"] if r["kind"] == "csc-source"]), 1001)
        self.assertLess((Path(base)/"index.json").stat().st_size, c.MAX_INDEX)

    def test_strict_json_duplicate_and_nonstandard_constant(self):
        original = self.observation_path.read_bytes()
        self.observation_path.write_bytes(original.replace(
            b'"projects":', b'"projects":[],"projects":', 1))
        with self.assertRaisesRegex(ValueError, "duplicate JSON property"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))
        self.observation_path.write_bytes(original.replace(
            b'"projects":', b'"unexpected":NaN,"projects":', 1))
        with self.assertRaisesRegex(ValueError, "nonstandard JSON constant"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))

    def test_traversal_and_hardlink_not_isolated(self):
        with self.assertRaisesRegex(ValueError, "noncanonical/traversing"):
            c.safe_path(str(self.golden / "sub" / ".." / "A.cs"))
        project = self.observation["projects"][0]
        project["sources"][0]["path"] = str(self.copy / "sub" / ".." / "A.cs")
        self.save()
        with self.assertRaisesRegex(ValueError, "noncanonical/traversing"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))
        project["sources"][0]["path"] = str(self.source)
        self.save()
        self.source.unlink()
        import os
        try:
            os.link(self.original, self.source)
        except OSError:
            self.skipTest("hardlinks not available")
        with self.assertRaisesRegex(ValueError, "hardlink/alias"):
            c.build_inputs(str(self.graph_path), str(self.observation_path), str(self.golden))

    def test_r1_02_windows_path_fd_ctime_separation_and_id_guard(self):
        # Independent namespaces: Windows Python 3.12 ctime can differ on
        # path vs descriptor, but each baseline must remain unchanged.
        import os
        from types import SimpleNamespace
        for path in (self.source, self.graph_path, self.observation_path):
            before = path.lstat()
            p, stream, states = c.stable_open(path)
            with stream:
                self.assertEqual(stream.read(), path.read_bytes())
                c.ensure_stable(p, stream, states)
            self.assertEqual(states[0].st_ino, before.st_ino)
            self.assertEqual(states[0].st_ctime_ns, before.st_ctime_ns)
            self.assertEqual(c.hash_file(path)[0], digest(path))

        baseline = self.source.lstat()
        names = ("st_dev", "st_ino", "st_mode", "st_size",
                 "st_mtime_ns", "st_ctime_ns")
        values = {name: getattr(baseline, name) for name in names}
        changed_time = dict(values, st_ctime_ns=values["st_ctime_ns"] + 1)
        self.assertEqual(c._same_path_fd_identity(
            baseline, SimpleNamespace(**changed_time)), os.name == "nt")
        changed_file_id = dict(values, st_ino=values["st_ino"] + 1)
        self.assertFalse(c._same_path_fd_identity(
            baseline, SimpleNamespace(**changed_file_id)))
        changed_mtime = dict(values, st_mtime_ns=values["st_mtime_ns"] + 1000000000)
        self.assertFalse(c._same_path_fd_identity(
            baseline, SimpleNamespace(**changed_mtime)))

    def test_full_byte_identity_not_filename(self):
        other = self.copy / "DifferentName.cs"
        other.write_bytes(self.source.read_bytes())
        self.assertEqual(c.hash_file(self.source), c.hash_file(other))

    def test_same_size_mid_read_restore_is_refused(self):
        from unittest import mock
        source = self.source
        original = source.read_bytes()
        stable_open = c.stable_open
        def mutate_after_open(path):
            result = stable_open(path)
            if str(path) == str(source):
                source.write_bytes(b"X" * len(original))
                source.write_bytes(original)
            return result
        with mock.patch.object(c, "stable_open", side_effect=mutate_after_open):
            with self.assertRaisesRegex(ValueError, "concurrent file mutation"):
                c.hash_file(source)



if __name__ == "__main__":
    unittest.main()
