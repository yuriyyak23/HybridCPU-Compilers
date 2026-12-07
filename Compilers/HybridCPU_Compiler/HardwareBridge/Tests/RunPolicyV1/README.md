# Run policy v1 fixture conformance probe

This standalone test consumes exact session/result byte fixtures owned by Core for Prototype, Engineering and Qualification. It is a bounded read-only wire-shape and identity projection for HardwareBridge compatibility checks. It does not choose or resolve a validation mode, attest provenance, admit a capture, execute a tool, or write production artifacts; Core remains the policy authority.

Each fixture SHA-256 is pinned in `Program.cs` and must match its Core-owned bytes:

| Fixture | SHA-256 |
| --- | --- |
| `csharp-hls-run-policy-v1-session-prototype.json` | `d18a92dffef149c9d9ded9d57abf98c4f1ad7719d387cb6f6a2e05556e30e840` |
| `csharp-hls-run-policy-v1-result-prototype.json` | `8a5ae75e6b6561d8190b96cce980078e4154e76b2e6b98f45533816ac62f3932` |
| `csharp-hls-run-policy-v1-session-engineering.json` | `ff10abccc6d3d21cacd507382fb77fc22d99a4331808a0bac49d92dc62942998` |
| `csharp-hls-run-policy-v1-result-engineering.json` | `babbb5775403d4f1cd9b37ae3e0b4c0f9305d6cb243fc9b0e644e30f27c4015c` |
| `csharp-hls-run-policy-v1-session-qualification.json` | `9ee59db3305d6640c89e4e4ec75f48337bd3a5fb95fbe719e13bc0e32f7cc9ec` |
| `csharp-hls-run-policy-v1-result-qualification.json` | `c7805a69ad3a3b2dd3511ed420628467ecb3e03198c83d3225e37e8dff063a0e` |

The probe matches the Core and Studio reader bounds: 64 KiB inclusive, JSON depth 8, trimmed non-whitespace strings up to 256 characters, and at most 128 check or stage rows. It verifies explicit requested/effective mode equality in all three modes; accepts the Engineering `Provenance` warning while retaining `CandidateOnly`; accepts a Qualification `Refused` check without status promotion; and rejects a Qualification `Warning` mutation. It also refuses a legacy strict-request-shaped payload at the new policy-session reader boundary; this does not execute or qualify Core's production strict command path, which this reader-only probe does not modify. Parsing/refusal behavior here does not establish semantic completeness or publication acceptance.

Core-owned `compat-negative` fixtures are byte-pinned and each HB refusal is checked against Core's typed `PolicyRefusal` category:

| Fixture group | Expected Core category |
| --- | --- |
| Result snapshot/producer mismatch | `ResultSessionMismatch` |
| Result effective-mode mismatch | `EffectiveModeMismatch` |
| Result status promotion | `AdmissionPromotion` |
| Other malformed/unknown result envelope | `InvalidResultEnvelope` |
| Session requested-mode mismatch | `SessionModeMismatch` |
| Other malformed/unknown session envelope | `InvalidSessionEnvelope` |

This compares reader refusal categories for the shared vectors. It does not claim that HB resolves policy or shares Core's resolver implementation.

Run with:

```powershell
dotnet run --project Tests/RunPolicyV1/HardwareBridge.RunPolicyV1.ContractTests.csproj -c Release
```
