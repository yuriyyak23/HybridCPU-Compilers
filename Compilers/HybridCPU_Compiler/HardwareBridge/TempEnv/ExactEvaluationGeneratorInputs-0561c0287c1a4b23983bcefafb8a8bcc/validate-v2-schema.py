import copy, hashlib, json, platform, sys
from pathlib import Path
import jsonschema
root = Path(__file__).resolve().parent
repo = Path(__file__).resolve().parents[2]
schema_path = repo / 'HWIR/EvaluatedProjectGraph/exact-evaluation-v2.schema.json'
instance_path = root / 'positive-pack/evaluation.json'
schema_bytes = schema_path.read_bytes()
instance_bytes = instance_path.read_bytes()
schema = json.loads(schema_bytes)
instance = json.loads(instance_bytes)
jsonschema.Draft202012Validator.check_schema(schema)
validator = jsonschema.Draft202012Validator(schema)
positive_errors = list(validator.iter_errors(instance))
assert not positive_errors, [e.message for e in positive_errors]

def zero_row(item_type):
    value = copy.deepcopy(instance)
    row = next(row for node in value['graph']['nodes'] for row in node['generatorLineage']['inputs'] if row['itemType'] == item_type)
    row['byteLength'] = 0
    row['sha256'] = hashlib.sha256(b'').hexdigest()
    entry = next(entry for entry in value['inputs'] if entry['path'] == row['inputId'])
    entry['byteLength'] = 0
    entry['sha256'] = hashlib.sha256(b'').hexdigest()
    return list(validator.iter_errors(value))
analyzer_errors = zero_row('Analyzer')
assert analyzer_errors, 'zero-byte Analyzer unexpectedly passed schema'
non_generator = copy.deepcopy(instance)
entry = next(entry for entry in non_generator['inputs'] if entry['kind'] == 'compile-source')
entry['byteLength'] = 0
entry['sha256'] = hashlib.sha256(b'').hexdigest()
non_generator_errors = list(validator.iter_errors(non_generator))
assert non_generator_errors, 'zero-byte compile-source unexpectedly passed schema'
record = {
  'schema': 'hardwarebridge.exact-evaluation-v2-schema-validation/v1',
  'status': 'Pass',
  'validator': 'python-jsonschema ' + jsonschema.__version__ + '; Draft 2020-12',
  'command': 'python3 validate-v2-schema.py (executed in WSL Ubuntu)',
  'schemaPath': str(schema_path), 'schemaBytes': len(schema_bytes), 'schemaSha256': hashlib.sha256(schema_bytes).hexdigest(),
  'positiveSidecarPath': str(instance_path), 'positiveSidecarBytes': len(instance_bytes), 'positiveSidecarSha256': hashlib.sha256(instance_bytes).hexdigest(),
  'positiveEmptyAdditionalFile': {'itemType': 'AdditionalFiles', 'byteLength': 0, 'sha256': hashlib.sha256(b'').hexdigest()},
  'refusals': {'zeroByteAnalyzerErrors': len(analyzer_errors), 'zeroByteCompileSourceErrors': len(non_generator_errors)},
  'environment': {'platform': platform.platform(), 'python': sys.version.split()[0]}
}
raw = (json.dumps(record, indent=2) + '\n').encode()
(root / 'schema-validation.json').write_bytes(raw)
print(json.dumps(record, indent=2))
print('receiptBytes=' + str(len(raw)) + ' receiptSha256=' + hashlib.sha256(raw).hexdigest())
