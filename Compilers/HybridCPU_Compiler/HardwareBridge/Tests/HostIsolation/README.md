# Host isolation hostile fixture (experimental)

This opt-in Linux fixture exercises a narrow `bubblewrap` boundary with synthetic data. It is not a trusted attestation, production admission, or Qualification evidence. It never reads real secrets and never makes a real network request.

In addition to the bounded filesystem/network checks, it exercises process-group termination after a simulated timeout and cancellation of a synthetic parent/child/grandchild tree. Two injected failure cases check the fixture's own disposition model: a failed cleanup falls back to quarantine; if both cleanup and quarantine fail, the fixture records `NotRun` and verifies that the synthetic staged bytes remain available. These injected callbacks do not test production runner cleanup, quarantine, cancellation, or host integration. The evidence field `cleanupQuarantine` deliberately remains `NotRun` for the real host gate.

Run only in an authorized disposable WSL/Linux environment:

```sh
python3 Tests/HostIsolation/run_fixture.py --run --evidence /path/outside-source/host-isolation.json
```

Exit codes: `0` all exercised synthetic checks passed, `1` an exercised check failed, `77` capability/prerequisite unavailable (`NotRun`). Evidence records the run ID, fixture source hash, Python path/version, bwrap executable hash/version, exact sandbox argument shape, and each synthetic check. Injected cleanup/quarantine failures and process-tree cancellation are explicitly marked `syntheticOnly`; they do not upgrade `cleanupQuarantine` or `productionAdmission`. Evidence is unsigned and must not be used to claim real task/generator isolation without independent host review.
