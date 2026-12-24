using System;
using System.IO;
using System.Net.Http;
using MelonLoader.Il2CppAssemblyGenerator.Packages;
using MelonLoader.Il2CppAssemblyGenerator.Packages.Models;
using MelonLoader.Modules;
using MelonLoader.Utils;

namespace MelonLoader.Il2CppAssemblyGenerator
{
    internal class Core : MelonModule
    {
        internal static string BasePath = null;
        internal static string GameAssemblyPath = null;
        // The GameAssembly binary Cpp2IL and Il2CppInterop read. Differs from GameAssemblyPath on macOS ARM64, where it
        // is the x86_64 slice (see MacOSX86Slice)
        internal static string GeneratorGameAssemblyPath = null;
        internal static string ManagedPath = null;

        internal static HttpClient webClient = null;

        internal static ExecutablePackage cpp2il = null;
        internal static Cpp2IL_StrippedCodeRegSupport cpp2il_scrs = null;

        internal static Packages.Il2CppInterop il2cppinterop = null;
        internal static UnityDependencies unitydependencies = null;
        internal static DeobfuscationMap deobfuscationMap = null;
        internal static DeobfuscationRegex deobfuscationRegex = null;

        internal static bool AssemblyGenerationNeeded = false;

        internal static MelonLogger.Instance Logger;

        public override void OnInitialize()
        {
            Logger = LoggerInstance;

            webClient = new();
            webClient.DefaultRequestHeaders.Add("User-Agent", $"{Properties.BuildInfo.Name} v{Properties.BuildInfo.Version}");

            AssemblyGenerationNeeded = LoaderConfig.Current.UnityEngine.ForceRegeneration;
            
            GameAssemblyPath = MelonEnvironment.Il2CppGameAssemblyPath;
            ManagedPath = MelonEnvironment.MelonManagedDirectory;
            BasePath = MelonEnvironment.Il2CppAssemblyGeneratorDirectory;
        }

        private static int Run()
        {
            Config.Initialize();

            if (!LoaderConfig.Current.UnityEngine.ForceOfflineGeneration)
                RemoteAPI.Contact();

            Cpp2IL cpp2IL_netcore = new Cpp2IL();
            if (MelonUtils.IsWindows
                && (cpp2IL_netcore.VersionSem < Cpp2IL.NetCoreMinVersion))
                cpp2il = new Cpp2IL_NetFramework();
            else
                cpp2il = cpp2IL_netcore;
            cpp2il_scrs = new Cpp2IL_StrippedCodeRegSupport(cpp2il);

            il2cppinterop = new Packages.Il2CppInterop();
            unitydependencies = new UnityDependencies();
            deobfuscationMap = new DeobfuscationMap();
            deobfuscationRegex = new DeobfuscationRegex();

            Logger.Msg($"Using GameAssembly: {(string.IsNullOrEmpty(GameAssemblyPath) ? "null" : GameAssemblyPath)}");
            GeneratorGameAssemblyPath = GameAssemblyPath;
#if OSX && ARM64
            GeneratorGameAssemblyPath = FindX86Slice() ?? GameAssemblyPath;
#endif
            Logger.Msg($"Using Cpp2IL Version: {(string.IsNullOrEmpty(cpp2il.Version) ? "null" : cpp2il.Version)}");
            Logger.Msg($"Using Il2CppInterop Version = {(string.IsNullOrEmpty(il2cppinterop.Version) ? "null" : il2cppinterop.Version)}");
            Logger.Msg($"Using Unity Dependencies Version = {(string.IsNullOrEmpty(unitydependencies.Version) ? "null" : unitydependencies.Version)}");
            Logger.Msg($"Using Deobfuscation Regex = {(string.IsNullOrEmpty(deobfuscationRegex.Regex) ? "null" : deobfuscationRegex.Regex)}");

            if (!cpp2il.Setup()
                || !cpp2il_scrs.Setup()
                || !il2cppinterop.Setup()
                || !unitydependencies.Setup()
                || !deobfuscationMap.Setup())
                return 1;

            deobfuscationRegex.Setup();

            string CurrentGameAssemblyHash;
            Logger.Msg("Checking GameAssembly...");
            MelonDebug.Msg($"Last GameAssembly Hash: {Config.Values.GameAssemblyHash}");
            CurrentGameAssemblyHash = MelonUtils.ComputeSimpleSHA512Hash(GameAssemblyPath);
            // Generating from a different binary than the game's must regenerate once, and a game update must still
            // regenerate, so the stored hash covers both files when they differ
            if (GeneratorGameAssemblyPath != GameAssemblyPath)
                CurrentGameAssemblyHash = $"x86_64:{MelonUtils.ComputeSimpleSHA512Hash(GeneratorGameAssemblyPath)}:{CurrentGameAssemblyHash}";
            MelonDebug.Msg($"Current GameAssembly Hash: {CurrentGameAssemblyHash}");

            if (string.IsNullOrEmpty(Config.Values.GameAssemblyHash)
                || !Config.Values.GameAssemblyHash.Equals(CurrentGameAssemblyHash))
                AssemblyGenerationNeeded = true;

            if (!AssemblyGenerationNeeded)
            {
                Logger.Msg("Assembly is up to date. No Generation Needed.");
                return 0;
            }
            Logger.Msg("Assembly Generation Needed!");

            cpp2il.Cleanup();
            il2cppinterop.Cleanup();

            if (!cpp2il.Execute())
            {
                if (!LoaderConfig.Current.UnityEngine.KeepCpp2ILOutput)
                    cpp2il.Cleanup();
                return 1;
            }

            if (!il2cppinterop.Execute())
            {
                if (!LoaderConfig.Current.UnityEngine.KeepCpp2ILOutput)
                    cpp2il.Cleanup();
                il2cppinterop.Cleanup();
                return 1;
            }

            OldFiles_Cleanup();
            OldFiles_LAM();

            if (!LoaderConfig.Current.UnityEngine.KeepCpp2ILOutput)
                cpp2il.Cleanup();
            il2cppinterop.Cleanup();

            Logger.Msg("Assembly Generation Successful!");
            deobfuscationRegex.Save();
            Config.Values.GameAssemblyHash = CurrentGameAssemblyHash;
            Config.Save();

            return 0;
        }

#if OSX && ARM64
        // The x86_64 slice to generate from: MacOSX86Slice.FileName in the generator's folder if it exists, otherwise
        // extracted there from the game's GameAssembly if that is still universal. Null (generate from the ARM64 file,
        // with _PDM names) when neither works
        private static string FindX86Slice()
        {
            string slicePath = Path.Combine(BasePath, MacOSX86Slice.FileName);
            try
            {
                if (File.Exists(slicePath))
                {
                    if (MacOSX86Slice.IsThinX86_64(slicePath))
                    {
                        Logger.Msg($"Generating from the x86_64 slice at {slicePath}");
                        return slicePath;
                    }
                    Logger.Warning($"{slicePath} isn't a thin x86_64 Mach-O, ignoring it");
                }

                if (MacOSX86Slice.TryExtractX86_64Slice(GameAssemblyPath, slicePath, out string reason))
                {
                    Logger.Msg($"Extracted the x86_64 slice of {GameAssemblyPath} to {slicePath}, generating from it");
                    return slicePath;
                }

                Logger.Warning($"No x86_64 GameAssembly to generate from: {slicePath} doesn't exist and {GameAssemblyPath} can't provide one because {reason}. " +
                    "Generating from the ARM64 GameAssembly, so most obfuscated method names will end in _PDM and won't match mods built on Windows");
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to get the x86_64 GameAssembly slice, generating from the ARM64 GameAssembly: {ex}");
            }
            return null;
        }
#endif

        private static void OldFiles_Cleanup()
        {
            if (Config.Values.OldFiles.Count <= 0)
                return;
            for (int i = 0; i < Config.Values.OldFiles.Count; i++)
            {
                string filename = Config.Values.OldFiles[i];
                string filepath = Path.Combine(MelonEnvironment.Il2CppAssembliesDirectory, filename);
                if (File.Exists(filepath))
                {
                    Logger.Msg("Deleting " + filename);
                    File.Delete(filepath);
                }
            }
            Config.Values.OldFiles.Clear();
        }

        private static void OldFiles_LAM()
        {
            string[] filepathtbl = Directory.GetFiles(il2cppinterop.OutputFolder);
            string il2CppAssembliesDirectory = MelonEnvironment.Il2CppAssembliesDirectory;
            for (int i = 0; i < filepathtbl.Length; i++)
            {
                string filepath = filepathtbl[i];
                string filename = Path.GetFileName(filepath);
                Logger.Msg("Moving " + filename);
                Config.Values.OldFiles.Add(filename);
                string newfilepath = Path.Combine(il2CppAssembliesDirectory, filename);
                if (File.Exists(newfilepath))
                    File.Delete(newfilepath);
                Directory.CreateDirectory(il2CppAssembliesDirectory);
                File.Move(filepath, newfilepath);
            }
            Config.Save();
        }
    }
}