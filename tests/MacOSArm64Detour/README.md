# macOS ARM64 detour regression

Run on Apple Silicon with the Xcode command-line tools and .NET 10 SDK:

```sh
DOTNET=/absolute/path/to/dotnet bash tests/MacOSArm64Detour/run.sh
```

The native fixture compiles the production `MLMacOSJitCopy` function and checks
invalid ranges, overlap, RX and mixed-protection destinations, exact protection
restoration, `MAP_JIT` writes that leave the caller in JIT execute mode,
concurrent helper writers, and a `MAP_JIT` page patched while another thread
executes code on it. The managed fixture compares the wrapper's copy
lengths with MonoMod's actual ARM writer and verifies the 16-byte ARM64 absolute
jump sequence. It also parses the production `Core.cs` with the real C#
preprocessor symbols to verify that a net6 macOS ARM64 build installs the
protected wrapper before Harmony initializes. It uses no game files and changes
no system security settings.

The native mutex serializes calls through `MLMacOSJitCopy`; it does not suspend
arbitrary threads executing the destination or serialize unrelated patching
libraries. Writes to `MAP_JIT` memory use the per-thread JIT write switch, so
other threads keep executing that memory; writes elsewhere still change page
protection, so callers still need a lifecycle point where those targets are not
running.
