# Experimental EFT 1.3.5.1.48982 bootstrap

This is an opt-in compatibility experiment for the Windows x64 IL2CPP client,
based on `5.0x-dev`. It exposes the native entry points needed by Il2CppInterop
and redirects PlayerPrefs through native-backed outer methods. It does not
constitute a supported SPT release or a complete installation procedure.

## Scope and prerequisites

The exact game and Unity binaries must match `profile-48982.json` (Unity
6000.5.7f1). A legitimate game installation must be copied into a separate SPT
development directory. The bootstrap checks the executable name, the
`SPT_Runtime` directory, both file hashes, and initialized wrapper hashes before
publishing aliases. A mismatched build exits instead of continuing to BepInEx.

The following must already be supplied by a compatible development environment:

- Native initialization and metadata support for this game build. This project
  runs **after** the native runtime is initialized; it does not initialize or
  decrypt the game image or provide a metadata/backend implementation.
- Matching generated interop assemblies and BepInXDX. Local testing used
  BepInXDX BE57, 185 generated interop assemblies, and CoreCLR 10.0.12.
- A Doorstop build able to hook a configured IL2CPP initialization export before
  loading the managed entry point. The local prototype used an `init_symbol`
  extension; that Doorstop change is outside this repository.
- A matching SPT development server and profile. No server changes, profile,
  third-party mods, game files, metadata dumps, or interop binaries are supplied.

The regular `SPTushonka.PrePatch` must not run alongside this bootstrap: both
own native startup adaptation. Its existing code is not replaced or claimed to
support this build. The experiment is deliberately outside `Modules.slnx` and
the default build output.

## Build and activation

From the repository root, with .NET SDK 10 installed:

```powershell
dotnet build Modules.slnx -c Release -p:GameDir="<prepared SPT development directory>"
dotnet build experimental/eft-48982/CompatibilityBootstrap.csproj -c Release -p:GameDir="<prepared SPT development directory>"
```

`GameDir` supplies existing `BepInEx/core` and `BepInEx/interop` references.
The standalone bootstrap only needs `Iced.dll`; alternatively pass
`-p:IcedAssembly="<path to Iced.dll>"`.

In the already prepared development installation, put
`SPT.CompatibilityBootstrap.dll` next to `BepInEx.Unity.IL2CPP.dll` under
`BepInEx/core` and make it Doorstop's managed target assembly. Stage the six
client plugin assemblies under `BepInEx/plugins/sptushonka`. Do not stage the
regular prepatch DLL from the aggregate build for this experiment.

Create `compatibility-bootstrap-config.json` next to the bootstrap:

```json
{
  "enableExperimental48982": true,
  "mode": "preloader"
}
```

`probe` runs the native API checks without entering BepInEx. `preloader` also
sets the process-local `SPTushonka.Experimental.Eft48982` AppContext switch and
then calls BepInEx's managed entry point. That switch selects the native-backed
PlayerPrefs patches; without it, the existing upstream PlayerPrefs path is
unchanged. A missing opt-in or unknown mode is rejected before aliases are
installed. This is not a launcher and does not supply the prerequisite native
loader or its configuration.

Reports are written under the test installation's `BepInEx` directory as
`compatibility-bootstrap-report.json` and `compatibility-icall-report.json`.
PlayerPrefs are stored in `SPT_Runtime/user/sptRegistry/registry.json`; malformed
JSON is preserved under a unique `.invalid-*` name before an empty store starts.
Native-less/unstripped methods are skipped rather than passed to Harmony.
`GetFloat` is such a method on this build and is not claimed to be redirected.

## How the native layer works

- `ExportAliases` publishes a new owned export directory while retaining the
  original names, ordinals, and addresses. It does not rename the game's table.
- `OwnedNativeAdapters` owns executable adapter allocations, relocation, and
  unwind registrations. Original wrapper bytes remain unchanged. The profile
  contains 38 accessor, tail-call, or cloned-wrapper adaptation plans.
- A resolver adapter first tries the original ICall resolver, then translates
  known canonical names to hash-checked native key addresses. The manifest has
  2,624 entries; this is a mapping inventory, not 2,624 runtime test results.
- The runtime-invoke alias targets the real function body so Harmony does not
  detour a five-byte thunk adjacent to another export. A hash-checked
  `mono_class_setup_vtable` alias routes to this build's class initializer.
- A startup probe verifies domain enumeration and a known method lookup/token
  before entering BepInEx. Successful startup roots the owned mappings for the
  process lifetime. Standalone fixtures cover restoration and disposal.

## Manifest provenance and limits

`profile-48982.json` stores canonical API names, ordinals, offsets, hashes, and
small generated adapter instructions. It contains no captured function bodies,
encrypted keys, game binaries, or metadata contents. Wrapper implementations
needed for cloning are read from the initialized game process at runtime.

The 235 export-name candidates were aligned using native export order and
checked through startup probes and the exercised client flow. This does not
independently establish every signature in that inventory. Wrapper hashes bind
the adaptation plans to the analyzed build. ICall candidates were checked
against matching generated method signatures and native argument flow before
recording wrapper/key hashes. Hashes detect drift; they do not prove semantic
equivalence or full gameplay compatibility. A version change requires fresh
analysis, not changing the two file hashes alone.

## Reproducible checks

The native tests use only small C/assembly fixture DLLs built from sources in
`tests`, not game files. They require Windows x64, the Visual Studio C++ build
tools, PowerShell 7, .NET SDK 10, and Iced from the matching BepInEx core:

```powershell
pwsh -File experimental/eft-48982/tests/build-and-test.ps1 -IcedAssembly "<path to Iced.dll>"
dotnet run --project experimental/playerprefs-tests/PlayerPrefsTests.csproj -c Release
```

The native fixture checks export-name/ordinal preservation, forwarded/data
exports, invalid input rejection, rollback, memory protection, adapter calls,
RIP-relative relocation, and copied unwind prologues. The PlayerPrefs checks
cover defaults, numeric round trips, Unicode, type mismatches, deletion,
concurrent saves, and recovery without discarding malformed input.

Validation on 2026-11-29:

| Check | Observed result |
| --- | --- |
| PR aggregate modules build against 48982 interop | Passed, no warnings/errors on the final incremental build |
| PR standalone bootstrap build | Passed; existing linked `PeView` nullable warning |
| Native fixture suite from PR source | 76 checks passed |
| PlayerPrefs store regression suite from PR source | 8 checks passed |
| Pre-refactor local prototype on EFT 1.3.5.1.48982 | Native startup, SPT profile load, rendered main menu and inventory observed; no Error/Fatal BepInEx log entries in that bounded run |
| Portable PR bootstrap and opt-in PlayerPrefs wiring in game | Core-only 180-second run passed: rendered main menu and Gear inventory visually inspected, 13 native-backed PlayerPrefs methods redirected, no Error/Fatal BepInEx log entries |
| Raid start, combat, extraction, save after raid | Not verified |
| Other game builds, Wine, complete native API coverage | Not verified |

The earlier prototype run also had local third-party mod ports installed. The
subsequent core-only run used the PR source at `d6321e1`, six SPT client modules
plus a test-only screen traversal/diagnostic plugin, and no third-party client
or server mods. It used a synthetic QA profile with tutorial completion already
set. The five original EFT settings files were unchanged; test display values
were restored and owned game/server processes stopped after observation.
This bounded run did not test normal game exit or new-profile/tutorial flow.

Third-party ports and personal gameplay settings are intentionally outside
this change. Independent reproduction and raid lifecycle testing remain the
next review milestones. Keep this work in draft until those gaps are resolved.
