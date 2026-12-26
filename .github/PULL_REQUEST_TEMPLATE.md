## Summary

Describe what changed and why. Keep Pull Requests focused on a single topic.

## Checklist

- [ ] Code, comments, UI text, commit messages, and documentation are in **English**.
- [ ] I agree that my contribution is licensed under **`AGPL-3.0-only`** with the additional Section 7 terms in [`NOTICE`](../NOTICE) (Inbound = Outbound, no CLA).
- [ ] Every commit is signed off with DCO (`git commit -s` / `Signed-off-by:`).
- [ ] No binary artifacts, keystores, copyrighted game files, or proprietary/source-available vendor SDK code were added.
- [ ] Any new NuGet package or third-party code uses an OSI-approved license compatible with `AGPL-3.0-only`.
- [ ] Relevant unit tests pass locally (`dotnet test tests/LibreHaptics.Player.Tests/LibreHaptics.Player.Tests.csproj -p:ProduceReferenceAssembly=false`).

## How Tested

- [ ] Unit tests (Linux / Windows)
- [ ] Desktop Linux / Windows runtime
- [ ] Meta Quest APK / Android Relay APK
- [ ] Hardware tested (specify device, e.g. TrueGear, TactSuit X40, Tactosy)
