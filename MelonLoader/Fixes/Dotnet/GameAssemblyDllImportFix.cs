#if OSX && NET6_0_OR_GREATER
using System;
using System.Reflection;
using System.Runtime.Loader;
using MelonLoader.Utils;

namespace MelonLoader.Fixes.Dotnet;

// Mods declare [DllImport("GameAssembly")], which the runtime's own probing can't find on macOS, where GameAssembly.dylib
// lives in the app bundle's Frameworks folder. ResolvingUnmanagedDll fires for any assembly in the default context once
// that probing fails, so those names are answered with the GameAssembly that is already loaded
internal static class GameAssemblyDllImportFix
{
    private static readonly string[] GameAssemblyNames = { "GameAssembly", "GameAssembly.dylib", "libGameAssembly", "libGameAssembly.dylib" };

    private static IntPtr _handle;
    private static bool _logged;

    internal static void Install()
    {
        if (!MelonUtils.IsGameIl2Cpp())
            return;

        try
        {
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveGameAssembly;
        }
        catch (Exception ex) { MelonLogger.Error(ex); }
    }

    private static IntPtr ResolveGameAssembly(Assembly assembly, string libraryName)
    {
        if (Array.IndexOf(GameAssemblyNames, libraryName) < 0)
            return IntPtr.Zero;

        try
        {
            // dlopen of an image that is already loaded returns that image
            if (_handle == IntPtr.Zero)
                _handle = System.Runtime.InteropServices.NativeLibrary.Load(MelonEnvironment.Il2CppGameAssemblyPath);

            if (!_logged)
            {
                _logged = true;
                MelonLogger.Msg($"Resolved DllImport \"{libraryName}\" from {assembly?.GetName().Name} to {MelonEnvironment.Il2CppGameAssemblyPath}");
            }

            return _handle;
        }
        catch (Exception ex)
        {
            MelonLogger.Error($"Failed to resolve DllImport \"{libraryName}\" to GameAssembly", ex);
            return IntPtr.Zero;
        }
    }
}
#endif
