# Xbox Series X GDK branch

Status: branch preparation only. No console executable, package, deployment, or hardware run has been verified.

## Repository and isolation

The original repository is `/Users/jeremy/Documents/Lips`. Its branch was `main` at
`aa1b283` when inspected on December 19, 2026. No remotes were configured.
`xbox-series-x-gdk` starts from that committed revision in a separate Git worktree.
The four locally modified source files and untracked `marketing/` directory remain
in the original checkout; they were neither committed nor copied into this branch.
Integrate those changes explicitly later if wanted.

The existing `LipsClone.slnx` contains one .NET SDK executable project:
`LipsClone.Game/LipsClone.Game.csproj`, targeting `net10.0` with `osx-arm64`
in RuntimeIdentifiers, unsafe code enabled, and FFmpeg.AutoGen 8.0.0.1.
`Program.Main` launches an SDL shell or standalone SDL gameplay session.
SDL2/SDL2_ttf bindings are vendored; FFmpeg is a native dependency.
The original solution and all its sources are unchanged on this branch.

## Added entry points

Run from the root of this worktree:

```sh
# Compile the linked models, scoring service and singer input contract only.
dotnet msbuild build/XboxSeriesX.proj -t:CheckCore

# Report local toolchain presence (PowerShell 7 required).
pwsh -NoProfile -File build/xbox/Preflight.ps1

# Xbox build entry point: currently fails with explicit blockers.
dotnet msbuild build/XboxSeriesX.proj

# Existing desktop build remains independent.
dotnet build LipsClone.slnx -c Release
```

`LipsClone.Core` links existing source files without moving or duplicating them.
It is a portable managed library, not an Xbox host. It intentionally excludes the
shell, media backends, song library, process launching and platform input.
A future Xbox host can reference it. The desktop still compiles its original sources
and does not reference this assembly; do not reference both assemblies in a host
without addressing the overlapping type definitions.

Preflight exits 1 when prerequisites are missing. On a configured machine it checks
presence only, not toolchain compatibility. It expects a Windows x64 Visual Studio
developer shell, PowerShell 7, GDKLatest, GXDKLatest, WindowsSdkDir, and dotnet,
cl.exe, link.exe, makepkg.exe and vswhere.exe on PATH. Missing environment variables
can mean an unconfigured shell rather than an absent installation. Validate the
installed edition against the licensed console documentation before choosing a
runtime or toolset. Build deliberately remains blocked even after preflight passes
until a real console host and build targets replace the final error.

## Observed environment and blockers

This host is macOS ARM64 with .NET SDK 10.0.403, runtime 10.0.14 and no .NET workloads.
PowerShell 7 is available. Preflight found no configured GDK/GXDK/Windows SDK roots
or MSVC, makepkg, or vswhere tools. A bounded search of Applications, Library,
Development and Downloads also found no GDK/GXDK installations. No Windows host or
remote build agent was supplied or tested. Licensed console SDK access and an
authorized Series X devkit have not been verified.

Work still required before a console build:

1. Provide a Windows x64 toolchain with licensed GDK Xbox extensions, a compatible
   Windows SDK and Visual Studio C++ tools. Confirm console program access and devkit.
2. Implement the console host using the installed SDK's supported integration.
   Evaluate the current Microsoft C# GDK projection/NativeAOT route against the
   licensed console requirements. Do not assume ordinary win-x64 output is a
   console executable or that a desktop AOT publish alone constitutes a port.
3. Port SDL rendering/font/input and microphone capture to supported console
   implementations. Validate FFmpeg bindings, native binaries, codecs, trimming
   and AOT compatibility. No console-native dependency binaries are included here.
4. Replace Homebrew/dylib paths in SdlFfmpegRuntimeState and MpvRuntimeState;
   replace external mpv/ffmpeg/ffplay, Python/Demucs and self-launch process flows
   in the gameplay runner, jukebox and vocal separation services. Consider
   preparing media and vocal separation offline. Verify supported console APIs.
5. Port filesystem paths, user settings and song storage to packaged assets and
   supported per-user save APIs; implement lifecycle, suspend/resume and user sign-in.
6. Add real title identity, MicrosoftGame.config and packaging assets from the
   authorized title configuration. No identity, publisher or signing data is invented.
7. Build, package, install and run on an authorized Series X devkit. Test controller
   navigation, microphone support, media playback, timing/scoring and suspend/resume.
   Only then report console deployment or runtime compatibility.

## References

- [Microsoft GDK public repository](https://github.com/microsoft/GDK): console access is limited to licensed partners.
- [SDK and tools](https://learn.microsoft.com/en-us/gaming/gdk/docs/gdk-dev/get-started/overviews/sdk-and-tools?view=gdk-2604): Windows SDK, Visual Studio and GDK requirements.
- [C# / XBOX GDK.NET](https://learn.microsoft.com/en-us/gaming/gdk/docs/gdk-dev/pc-dev/tutorials/get-started-with-custom-engine/gc-get-started-dotnet?view=gdk-2610): NativeAOT and console considerations. These Microsoft Learn pages now point to docs.xbox.com for current documentation; use the licensed current guidance for implementation.

## Validation on December 19, 2026

- `dotnet msbuild build/XboxSeriesX.proj -t:CheckCore`: passed.
- Desktop Release build: passed with 12 warnings in existing source (nullable
  annotations and CA2014 stackalloc). The initial network restore was blocked;
  using the existing local NuGet package cache as a source succeeded.
- `pwsh -NoProfile -File build/xbox/Preflight.ps1`: exit 1 as expected; only dotnet
  was detected among the checked toolchain commands.
- Default Xbox build entry point: exit 1 as expected at prerequisite checking.
- Original checkout HEAD, Git status and all four modified-source hashes: unchanged.
- Desktop sources and solution/project files: unchanged relative to branch base.
- Desktop runtime, NativeAOT, packaging and console hardware tests: not run.

For this restricted Mac environment the successful desktop validation used:

```sh
DOTNET_CLI_HOME="$PWD/.dotnet-home" DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  dotnet build LipsClone.slnx -c Release \
  --source /Users/jeremy/.nuget/packages -p:NuGetAudit=false \
  -p:UseSharedCompilation=false
```

The local cache path is specific to this Mac. Normal connected machines can use
the standard build command above. NuGet audit was disabled for this offline
compilation check; no dependency security audit was performed.
