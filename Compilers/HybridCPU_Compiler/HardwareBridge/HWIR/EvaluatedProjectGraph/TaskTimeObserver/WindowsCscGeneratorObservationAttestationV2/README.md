# Windows Csc generator observation attestation V2 reader

This additive verifier consumes the V2 signed envelope while retaining every V1 signed invocation, crosswalk, output, isolation, freshness, and cleanup field. The canonical signed payload adds `preObservationRequestSha256` and `resolvedOwnedSymbolBindingSha256` immediately after `projectNodeId`. Expected pins wrap the V1 expected-pin shape as `invocationPins` plus those two SHA-256 values.

Success is always `VerifiedObservationNotAdmitted`; it does not create a request, sign an attestation, prove generator callbacks, or authorize admission. V1 code and behavior are unchanged.

Build with the repository-pinned .NET SDK 11.0.101 (`global.json`, `rollForward=disable`):

```powershell
dotnet build WindowsCscGeneratorObservationAttestationV2.csproj -c Release
dotnet build ../../../../Tests/WindowsCscGeneratorObservationAttestationV2/WindowsCscGeneratorObservationAttestationV2.Tests.csproj -c Release -p:CoreCheckout=<path-to-CircuitWeave-main>
dotnet run --project ../../../../Tests/WindowsCscGeneratorObservationAttestationV2/WindowsCscGeneratorObservationAttestationV2.Tests.csproj -c Release --no-build -p:CoreCheckout=<path-to-CircuitWeave-main>
```

The focused tests verify the shared Core V2 fixture and reject mismatched pre-observation/symbol/run/node/invocation/output pins, signer/signature/schema/canonical mutations, stale timestamps, incomplete crosswalk or closure, unsuccessful execution, and failed cleanup.
