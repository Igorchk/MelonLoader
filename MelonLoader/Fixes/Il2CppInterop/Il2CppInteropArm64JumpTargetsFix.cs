#if NET6_0_OR_GREATER && OSX && ARM64

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Common.XrefScans;

namespace MelonLoader.Fixes.Il2CppInterop
{
    // Il2CppInterop's XrefScannerLowLevel.JumpTargets decodes x86, so on ARM64 the class-injection lookups that
    // the symbol hooks fix can't serve walk garbage. This replaces it with the ARM64 walk in Arm64JumpTargets
    internal static class Il2CppInteropArm64JumpTargetsFix
    {
        internal static void Install()
        {
            try
            {
                Type thisType = typeof(Il2CppInteropArm64JumpTargetsFix);

                MethodInfo jumpTargets = typeof(XrefScannerLowLevel).GetMethod(nameof(XrefScannerLowLevel.JumpTargets),
                    BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(IntPtr), typeof(bool) }, null);
                if (jumpTargets == null)
                    throw new Exception("Failed to get XrefScannerLowLevel.JumpTargets");

                MelonDebug.Msg("Patching Il2CppInterop XrefScannerLowLevel.JumpTargets for ARM64...");
                Core.HarmonyInstance.Patch(jumpTargets,
                    new HarmonyMethod(thisType.GetMethod(nameof(JumpTargets_Prefix), BindingFlags.NonPublic | BindingFlags.Static)));
            }
            catch (Exception e)
            {
                MelonLogger.Error(e);
            }
        }

        private static unsafe bool JumpTargets_Prefix(IntPtr codeStart, bool ignoreRetn, ref IEnumerable<IntPtr> __result)
        {
            List<IntPtr> targets = Arm64JumpTargets.Scan(codeStart, address => *(byte*)address, ignoreRetn).ToList();

            MelonLogger.Msg($"XrefScannerLowLevel.JumpTargets(0x{(long)codeStart:X}, ignoreRetn: {ignoreRetn}) -> ARM64 targets: [{string.Join(", ", targets.Select(t => $"0x{(long)t:X}"))}]");

            __result = targets;
            return false;
        }
    }
}

#endif
