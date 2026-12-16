using System;
using System.IO;
using System.Runtime.CompilerServices;
using SDViOS.Diagnostics;
using SDViOS.Loader;

namespace SDViOS.Compatibility
{
    /// <summary>
    /// Detects iOS execution tier at startup:
    /// 1. CS_DEBUGGED JIT enabled (TrollStore / SideJIT / StikDebug)
    /// 2. LLVM Full-AOT bundled core assemblies (private AOT IPA build)
    /// 3. Mono IL Interpreter fallback (stock sideload)
    /// </summary>
    public static class RuntimeJitDetector
    {
        public static bool IsJitAvailable { get; private set; }
        public static bool IsAotCoreBundled { get; private set; }
        public static bool HasXmlSerializersAssembly { get; private set; }
        public static string ExecutionModeSummary { get; private set; } = "Interpreter";

        public static void DetectAndLog()
        {
            try
            {
                IsJitAvailable = NativeBridge.IsJitEnabled();
                IsAotCoreBundled = !string.IsNullOrEmpty(GameHost.BundleDir) &&
                                   File.Exists(Path.Combine(GameHost.BundleDir, "Stardew Valley.dll"));
                HasXmlSerializersAssembly =
                    (!string.IsNullOrEmpty(GameHost.BundleDir) &&
                     File.Exists(Path.Combine(GameHost.BundleDir, "Stardew Valley.XmlSerializers.dll"))) ||
                    (!string.IsNullOrEmpty(GameHost.GameRootDir) &&
                     File.Exists(Path.Combine(GameHost.GameRootDir, "Stardew Valley.XmlSerializers.dll")));

                bool dynamicCode = RuntimeFeature.IsDynamicCodeSupported;
                bool dynamicCompiled = RuntimeFeature.IsDynamicCodeCompiled;

                if (IsAotCoreBundled && IsJitAvailable)
                    ExecutionModeSummary = "LLVM-AOT Core + JIT";
                else if (IsAotCoreBundled)
                    ExecutionModeSummary = "LLVM-AOT Core + Hybrid Interpreter";
                else if (IsJitAvailable)
                    ExecutionModeSummary = "JIT Active (CS_DEBUGGED)";
                else
                    ExecutionModeSummary = "Mono Interpreter (Stock W^X)";

                EngineLogger.Log(
                    $"[RuntimeJitDetector] Mode={ExecutionModeSummary}, CS_DEBUGGED={IsJitAvailable}, " +
                    $"AotCoreBundled={IsAotCoreBundled}, XmlSerializers={HasXmlSerializersAssembly}, " +
                    $"DynamicCode={dynamicCode}, DynamicCompiled={dynamicCompiled}");
            }
            catch (Exception ex)
            {
                EngineLogger.LogWarning($"[RuntimeJitDetector] Detection warning: {ex.Message}");
            }
        }
    }
}
