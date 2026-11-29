import sys, tempfile, pathlib, json, uuid
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "HWIR" / "EvaluatedProjectGraph"))
from test_segmented_csc_capture_v2 import ClosureTests, digest
import segmented_csc_capture_v2 as c
f=ClosureTests('test_positive_capture_and_byte_replay'); f.setUp()
try:
    original=f.golden/'B.cs'; source=f.copy/'B.cs'
    original.write_bytes(b'public class B { public int Value => 7; }\n'); source.write_bytes(original.read_bytes())
    f.graph['nodes'][0]['compileFiles'].append(str(original))
    f.graph['nodes'][0]['globalProperties']['TargetFramework']='net11.0'
    p=f.observation['projects'][0]
    p['sources'].append({'path':str(source),'logicalPath':'project/B.cs','sha256':digest(source),'origin':'evaluated','originalPath':str(original)})
    p['argv'].append(str(source)); f.save()
    output=str(pathlib.Path(tempfile.gettempdir())/('hb-core-multifile-' + uuid.uuid4().hex))
    root=c.capture(str(f.graph_path),str(f.observation_path),str(f.golden),output)
    print('workspace='+output); print('indexSha256='+digest(pathlib.Path(output)/'index.json')); print('rootSha256='+root)
    for item in json.loads((pathlib.Path(output)/'index.json').read_bytes())['entries']:
        print('INPUT',item['kind'],item['logicalPath'],item['sha256'],item['bytes'])
finally: f.tearDown()

