# Process isolation receipt v1 reader

This focused executable consumes the shared candidate fixture and refusal vectors. Expected identities and limits are supplied independently in the test harness; a receipt cannot choose its own pins. It checks a 256 KiB document bound, at most 128 artifacts (each 1 through 64 MiB), exact member names and order (including duplicate detection), Prototype mode equality, CandidateOnly disposition, no capabilities, successful non-cancelled execution, cleanup claims, process and grant pins, publication pins, and ordinally sorted artifact metadata. The artifact-set digest is recomputed from the canonical domain and rows before comparison with the receipt and independent pins.

`StructuralBindingMatched` only means the document matches the supplied expected context. It does not authenticate that a live process ran with these properties. The result always reports `NotAdmitted` and `AuthenticationEstablished=false`. This reader does not activate a writer or host route.

Run with:

```powershell
dotnet run --project Tests\ProcessIsolationReceiptV1\HardwareBridge.ProcessIsolationReceiptV1.ContractTests.csproj
```
