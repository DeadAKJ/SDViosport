using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using SDViOS.Diagnostics;
using SDViOS.Loader;

namespace SDViOS.Compatibility
{
    public static class RuntimeSmapiPatcher
    {
        private static DefaultAssemblyResolver CreateResolver(string targetDllPath)
        {
            var resolver = new DefaultAssemblyResolver();
            try
            {
                string? dir = Path.GetDirectoryName(targetDllPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    resolver.AddSearchDirectory(dir);

                if (!string.IsNullOrEmpty(GameHost.BundleDir) && Directory.Exists(GameHost.BundleDir))
                    resolver.AddSearchDirectory(GameHost.BundleDir);

                if (!string.IsNullOrEmpty(GameHost.GameRootDir) && Directory.Exists(GameHost.GameRootDir))
                    resolver.AddSearchDirectory(GameHost.GameRootDir);

                if (!string.IsNullOrEmpty(GameHost.DocumentsDir) && Directory.Exists(GameHost.DocumentsDir))
                    resolver.AddSearchDirectory(GameHost.DocumentsDir);

                string docSmapiInternal = Path.Combine(GameHost.DocumentsDir, "smapi-internal");
                if (Directory.Exists(docSmapiInternal))
                    resolver.AddSearchDirectory(docSmapiInternal);

                string bundleSmapiInternal = Path.Combine(GameHost.BundleDir, "smapi-internal");
                if (Directory.Exists(bundleSmapiInternal))
                    resolver.AddSearchDirectory(bundleSmapiInternal);
            }
            catch (Exception ex)
            {
                EngineLogger.LogWarning($"[RuntimeSmapiPatcher] Resolver directory setup warning: {ex.Message}");
            }
            return resolver;
        }

        public static string EnsureSmapiPatched(string smapiDllPath)
        {
            if (string.IsNullOrEmpty(smapiDllPath) || !File.Exists(smapiDllPath))
                return smapiDllPath;

            try
            {
                byte[] smapiBytes = File.ReadAllBytes(smapiDllPath);
                var resolver = CreateResolver(smapiDllPath);
                var readerParams = new ReaderParameters { AssemblyResolver = resolver };

                using var asm = AssemblyDefinition.ReadAssembly(new MemoryStream(smapiBytes), readerParams);
                var mod = asm.MainModule;
                bool modified = false;

                // 1. Neutralize SCore.Dispose (both parameterless and bool overloads)
                var scoreType = mod.GetType("StardewModdingAPI.Framework.SCore");
                if (scoreType != null)
                {
                    foreach (var m in scoreType.Methods.Where(m => m.Name == "Dispose").ToList())
                    {
                        if (m.HasBody && (m.Body.Instructions.Count > 1 || m.Body.Instructions[0].OpCode != OpCodes.Ret))
                        {
                            m.Body.Instructions.Clear();
                            m.Body.Variables.Clear();
                            m.Body.ExceptionHandlers.Clear();
                            m.Body.GetILProcessor().Emit(OpCodes.Ret);
                            modified = true;
                            EngineLogger.Log($"[RuntimeSmapiPatcher] Neutralized SCore.Dispose (params: {m.Parameters.Count}) to pure no-op.");
                        }
                    }

                    // 2. Neutralize SCore.OnGameExiting
                    var onExiting = scoreType.Methods.FirstOrDefault(m => m.Name == "OnGameExiting");
                    if (onExiting != null && onExiting.HasBody && (onExiting.Body.Instructions.Count > 1 || onExiting.Body.Instructions[0].OpCode != OpCodes.Ret))
                    {
                        onExiting.Body.Instructions.Clear();
                        onExiting.Body.Variables.Clear();
                        onExiting.Body.ExceptionHandlers.Clear();
                        onExiting.Body.GetILProcessor().Emit(OpCodes.Ret);
                        modified = true;
                        EngineLogger.Log("[RuntimeSmapiPatcher] Neutralized SCore.OnGameExiting to pure no-op.");
                    }
                }

                // 3. Neutralize SGameRunner.OnExiting
                var runnerType = mod.GetType("StardewModdingAPI.Framework.SGameRunner");
                if (runnerType != null)
                {
                    var onExiting = runnerType.Methods.FirstOrDefault(m => m.Name == "OnExiting");
                    if (onExiting != null && onExiting.HasBody && (onExiting.Body.Instructions.Count > 1 || onExiting.Body.Instructions[0].OpCode != OpCodes.Ret))
                    {
                        onExiting.Body.Instructions.Clear();
                        onExiting.Body.Variables.Clear();
                        onExiting.Body.ExceptionHandlers.Clear();
                        onExiting.Body.GetILProcessor().Emit(OpCodes.Ret);
                        modified = true;
                        EngineLogger.Log("[RuntimeSmapiPatcher] Neutralized SGameRunner.OnExiting to pure no-op.");
                    }
                }

                // 4. ConfigureAssemblyResolver: Add AppContext.BaseDirectory so Mono.Cecil can resolve BCL runtime assemblies
                if (PatchConfigureAssemblyResolver(mod))
                    modified = true;

                // 5. ReferenceToInvalidMemberFinder: Guard method validation to only target game assemblies
                if (PatchReferenceToInvalidMemberFinder(mod))
                    modified = true;

                // 6. ModContentManager & CoreAssetPropagator: Prevent eager tilesheet Texture2D loading and background map reloads
                if (PatchModContentManagerAndCoreAssetPropagator(mod))
                    modified = true;

                // 7. AssemblyLoader cache hooks: enable persistent rewritten mod assembly caching via ModAssemblyCache
                if (PatchAssemblyLoaderCache(mod))
                    modified = true;

                if (!modified)
                {
                    EngineLogger.Log($"[RuntimeSmapiPatcher] '{smapiDllPath}' is already patched.");
                    return smapiDllPath;
                }

                using var msOut = new MemoryStream();
                asm.Write(msOut);
                byte[] patchedBytes = msOut.ToArray();

                // Save patched assembly: try original path first, fall back to smapi-internal cache
                return SavePatchedAssembly(smapiDllPath, patchedBytes);
            }
            catch (Exception ex)
            {
                EngineLogger.LogError($"[RuntimeSmapiPatcher] Could not patch SMAPI assembly '{smapiDllPath}': {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                return smapiDllPath;
            }
        }

        public static string EnsureGameRunnerPatched(string sdvDllPath)
        {
            if (string.IsNullOrEmpty(sdvDllPath) || !File.Exists(sdvDllPath))
                return sdvDllPath;

            try
            {
                byte[] sdvBytes = File.ReadAllBytes(sdvDllPath);
                var resolver = CreateResolver(sdvDllPath);
                var readerParams = new ReaderParameters { AssemblyResolver = resolver };

                using var asm = AssemblyDefinition.ReadAssembly(new MemoryStream(sdvBytes), readerParams);
                var mod = asm.MainModule;
                bool modified = false;

                var runnerType = mod.GetType("StardewValley.GameRunner");
                if (runnerType != null)
                {
                    var killHandler = runnerType.Methods.FirstOrDefault(m => m.Name == "<.ctor>b__11_1");
                    if (killHandler != null && killHandler.HasBody && (killHandler.Body.Instructions.Count > 1 || killHandler.Body.Instructions[0].OpCode != OpCodes.Ret))
                    {
                        killHandler.Body.Instructions.Clear();
                        killHandler.Body.Variables.Clear();
                        killHandler.Body.ExceptionHandlers.Clear();
                        killHandler.Body.GetILProcessor().Emit(OpCodes.Ret);
                        modified = true;
                        EngineLogger.Log("[RuntimeSmapiPatcher] Neutralized GameRunner.<.ctor>b__11_1 (Process.Kill handler).");
                    }

                    // Scan all methods in GameRunner for any remaining Process.Kill instructions
                    foreach (var m in runnerType.Methods)
                    {
                        if (m.HasBody)
                        {
                            var il = m.Body.GetILProcessor();
                            foreach (var inst in m.Body.Instructions.ToList())
                            {
                                if (inst.Operand is MethodReference mr && mr.Name == "Kill" && mr.DeclaringType.Name == "Process")
                                {
                                    il.Replace(inst, il.Create(OpCodes.Nop));
                                    modified = true;
                                    EngineLogger.Log($"[RuntimeSmapiPatcher] Replaced Process.Kill with Nop in GameRunner.{m.Name}.");
                                }
                            }
                        }
                    }
                }

                var locMgrType = mod.GetType("StardewValley.LocalizedContentManager");
                if (locMgrType != null)
                {
                    var getContentRootMethod = locMgrType.Methods.FirstOrDefault(m => m.Name == "GetContentRoot");
                    if (getContentRootMethod != null && getContentRootMethod.HasBody)
                    {
                        foreach (var inst in getContentRootMethod.Body.Instructions)
                        {
                            // Replace ldc.i4.s 40 (Static | NonPublic) with 56 (Static | Public | NonPublic)
                            if (inst.OpCode == OpCodes.Ldc_I4_S && Convert.ToInt32(inst.Operand) == 40)
                            {
                                inst.Operand = (sbyte)56;
                                modified = true;
                                EngineLogger.Log("[RuntimeSmapiPatcher] Patched LocalizedContentManager.GetContentRoot BindingFlags 40 -> 56 (Static | Public | NonPublic).");
                            }
                        }
                    }
                }

                if (PatchNetRectangle(mod))
                    modified = true;

                if (PatchGameLocationNativeTileHooks(mod))
                    modified = true;

                if (!modified)
                {
                    EngineLogger.Log($"[RuntimeSmapiPatcher] '{sdvDllPath}' is already patched.");
                    return sdvDllPath;
                }

                using var msOut = new MemoryStream();
                asm.Write(msOut);
                byte[] patchedBytes = msOut.ToArray();

                return SavePatchedAssembly(sdvDllPath, patchedBytes);
            }
            catch (Exception ex)
            {
                EngineLogger.LogError($"[RuntimeSmapiPatcher] Could not patch SDV assembly '{sdvDllPath}': {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
                return sdvDllPath;
            }
        }

        private static bool PatchGameLocationNativeTileHooks(ModuleDefinition mod)
        {
            try
            {
                var glType = mod.GetType("StardewValley.GameLocation");
                if (glType == null) return false;

                if (glType.Fields.Any(f => f.Name == "SDViOS_TileIndexHook"))
                {
                    EngineLogger.Log("[RuntimeSmapiPatcher] GameLocation native tile hooks already patched.");
                    return false;
                }

                var mGetTileIdx = glType.Methods.FirstOrDefault(m =>
                    m.Name == "getTileIndexAt" &&
                    m.HasBody &&
                    m.Parameters.Count == 4 &&
                    m.Parameters[0].ParameterType.FullName == "System.Int32" &&
                    m.Parameters[1].ParameterType.FullName == "System.Int32" &&
                    m.Parameters[2].ParameterType.FullName == "System.String" &&
                    m.Parameters[3].ParameterType.FullName == "System.String");

                var mDoesHaveProp = glType.Methods.FirstOrDefault(m =>
                    m.Name == "doesTileHaveProperty" &&
                    m.HasBody &&
                    m.Parameters.Count == 5 &&
                    m.Parameters[0].ParameterType.FullName == "System.Int32" &&
                    m.Parameters[1].ParameterType.FullName == "System.Int32" &&
                    m.Parameters[2].ParameterType.FullName == "System.String" &&
                    m.Parameters[3].ParameterType.FullName == "System.String" &&
                    m.Parameters[4].ParameterType.FullName == "System.Boolean");

                if (mGetTileIdx == null && mDoesHaveProp == null)
                    return false;

                (GenericInstanceType FuncType, MethodReference InvokeMethod) CreateFuncType(params TypeReference[] typeArgs)
                {
                    var openFunc = new TypeReference("System", $"Func`{typeArgs.Length}", mod, mod.TypeSystem.CoreLibrary);
                    for (int i = 0; i < typeArgs.Length; i++)
                        openFunc.GenericParameters.Add(new GenericParameter($"T{i}", openFunc));

                    var genFunc = new GenericInstanceType(openFunc);
                    foreach (var ta in typeArgs)
                        genFunc.GenericArguments.Add(ta);

                    var invoke = new MethodReference("Invoke", openFunc.GenericParameters[^1], genFunc) { HasThis = true };
                    for (int i = 0; i < typeArgs.Length - 1; i++)
                        invoke.Parameters.Add(new ParameterDefinition(openFunc.GenericParameters[i]));

                    return (genFunc, invoke);
                }

                var objRef = mod.TypeSystem.Object;
                var intRef = mod.TypeSystem.Int32;
                var strRef = mod.TypeSystem.String;
                var boolRef = mod.TypeSystem.Boolean;
                var fieldAttrs = FieldAttributes.Public | FieldAttributes.Static;

                var (idxHookType, idxHookInvoke) = CreateFuncType(objRef, intRef, intRef, strRef, strRef, intRef);
                var fIdxHook = new FieldDefinition("SDViOS_TileIndexHook", fieldAttrs, idxHookType);
                glType.Fields.Add(fIdxHook);

                var (propHookType, propHookInvoke) = CreateFuncType(objRef, intRef, intRef, strRef, strRef, boolRef, objRef);
                var fPropHook = new FieldDefinition("SDViOS_TilePropHook", fieldAttrs, propHookType);
                var fPropFallthrough = new FieldDefinition("SDViOS_TilePropFallthrough", fieldAttrs, objRef);
                glType.Fields.Add(fPropHook);
                glType.Fields.Add(fPropFallthrough);

                if (mGetTileIdx != null)
                {
                    mGetTileIdx.Body.SimplifyMacros();
                    mGetTileIdx.Body.InitLocals = true;
                    var resVar = new VariableDefinition(intRef);
                    mGetTileIdx.Body.Variables.Add(resVar);

                    var origStart = mGetTileIdx.Body.Instructions[0];
                    var il = mGetTileIdx.Body.GetILProcessor();
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldsfld, fIdxHook));
                    il.InsertBefore(origStart, il.Create(OpCodes.Brfalse, origStart));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldsfld, fIdxHook));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_1));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_2));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_3));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg, mGetTileIdx.Parameters[3]));
                    il.InsertBefore(origStart, il.Create(OpCodes.Callvirt, idxHookInvoke));
                    il.InsertBefore(origStart, il.Create(OpCodes.Dup));
                    il.InsertBefore(origStart, il.Create(OpCodes.Stloc, resVar));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldc_I4, int.MinValue));
                    il.InsertBefore(origStart, il.Create(OpCodes.Beq, origStart));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldloc, resVar));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ret));
                    mGetTileIdx.Body.OptimizeMacros();
                }

                if (mDoesHaveProp != null)
                {
                    mDoesHaveProp.Body.SimplifyMacros();
                    mDoesHaveProp.Body.InitLocals = true;
                    var resVar = new VariableDefinition(objRef);
                    mDoesHaveProp.Body.Variables.Add(resVar);

                    var origStart = mDoesHaveProp.Body.Instructions[0];
                    var il = mDoesHaveProp.Body.GetILProcessor();
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldsfld, fPropHook));
                    il.InsertBefore(origStart, il.Create(OpCodes.Brfalse, origStart));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldsfld, fPropHook));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_1));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_2));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_3));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg, mDoesHaveProp.Parameters[3]));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldarg, mDoesHaveProp.Parameters[4]));
                    il.InsertBefore(origStart, il.Create(OpCodes.Callvirt, propHookInvoke));
                    il.InsertBefore(origStart, il.Create(OpCodes.Dup));
                    il.InsertBefore(origStart, il.Create(OpCodes.Stloc, resVar));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldsfld, fPropFallthrough));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ceq));
                    il.InsertBefore(origStart, il.Create(OpCodes.Brtrue, origStart));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ldloc, resVar));
                    il.InsertBefore(origStart, il.Create(OpCodes.Castclass, strRef));
                    il.InsertBefore(origStart, il.Create(OpCodes.Ret));
                    mDoesHaveProp.Body.OptimizeMacros();
                }

                EngineLogger.Log("[RuntimeSmapiPatcher] Patched GameLocation.getTileIndexAt & doesTileHaveProperty with native Rust mmap tile hooks.");
                return true;
            }
            catch (Exception ex)
            {
                EngineLogger.LogWarning($"[RuntimeSmapiPatcher] PatchGameLocationNativeTileHooks warning: {ex.Message}");
                return false;
            }
        }

        private static bool PatchNetRectangle(ModuleDefinition mod)
        {
            var netRectType = mod.GetType("Netcode.NetRectangle");
            if (netRectType == null)
            {
                EngineLogger.LogWarning("[RuntimeSmapiPatcher] Netcode.NetRectangle not found in assembly.");
                return false;
            }

            // Check if already patched and healthy
            var getValueExisting = netRectType.Methods.FirstOrDefault(m => m.Name == "get_Value" && m.ReturnType.FullName == "Microsoft.Xna.Framework.Rectangle");
            var getXExisting = netRectType.Methods.FirstOrDefault(m => m.Name == "get_X");

            bool isHealthy = getValueExisting != null &&
                             getValueExisting.HasBody &&
                             getValueExisting.Body.Instructions.Count >= 2 &&
                             getValueExisting.Body.Instructions[1].Operand is FieldReference gvFr &&
                             gvFr.FieldType.FullName == "T" &&
                             getXExisting != null &&
                             getXExisting.HasBody &&
                             getXExisting.Body.Instructions.Count >= 2 &&
                             getXExisting.Body.Instructions[1].OpCode == OpCodes.Ldflda &&
                             getXExisting.Body.Instructions[1].Operand is FieldReference gxFr &&
                             gxFr.FieldType.FullName == "T";

            if (isHealthy)
            {
                EngineLogger.Log("[RuntimeSmapiPatcher] Netcode.NetRectangle is already correctly patched and healthy. Skipping.");
                return false;
            }

            var setMethod = netRectType.Methods.FirstOrDefault(m => m.Name == "Set" && m.Parameters.Count == 1);
            if (setMethod == null)
            {
                EngineLogger.LogWarning("[RuntimeSmapiPatcher] Netcode.NetRectangle.Set(Rectangle) not found.");
                return false;
            }
            var rectType = setMethod.Parameters[0].ParameterType; // Concrete Microsoft.Xna.Framework.Rectangle

            var getTop = netRectType.Methods.FirstOrDefault(m => m.Name == "get_Top");
            if (getTop == null || !getTop.HasBody || getTop.Body.Instructions.Count < 2 || !(getTop.Body.Instructions[1].Operand is FieldReference))
            {
                EngineLogger.LogWarning("[RuntimeSmapiPatcher] Netcode.NetRectangle.get_Top instruction format unexpected.");
                return false;
            }
            var origValueFr = (FieldReference)getTop.Body.Instructions[1].Operand;

            // 1. Add or heal concrete public Rectangle get_Value()
            var getValue = getValueExisting;
            if (getValue == null)
            {
                getValue = new MethodDefinition(
                    "get_Value",
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                    rectType);
                netRectType.Methods.Add(getValue);
                EngineLogger.Log($"[RuntimeSmapiPatcher] Added NetRectangle.get_Value() with concrete return type: {rectType.FullName}.");
            }
            else
            {
                getValue.Body.Instructions.Clear();
                getValue.Body.Variables.Clear();
                getValue.Body.ExceptionHandlers.Clear();
                EngineLogger.Log("[RuntimeSmapiPatcher] Re-initializing existing NetRectangle.get_Value().");
            }
            var ilGet = getValue.Body.GetILProcessor();
            ilGet.Emit(OpCodes.Ldarg_0);
            ilGet.Emit(OpCodes.Ldfld, origValueFr);
            ilGet.Emit(OpCodes.Ret);

            // 2. Add or heal concrete public void set_Value(Rectangle value)
            var setValue = netRectType.Methods.FirstOrDefault(m => m.Name == "set_Value" && m.Parameters.Count == 1);
            if (setValue == null)
            {
                setValue = new MethodDefinition(
                    "set_Value",
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                    mod.TypeSystem.Void);
                setValue.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, rectType));
                var ilSet = setValue.Body.GetILProcessor();
                ilSet.Emit(OpCodes.Ldarg_0);
                ilSet.Emit(OpCodes.Ldarg_1);
                ilSet.Emit(OpCodes.Callvirt, setMethod);
                ilSet.Emit(OpCodes.Ret);
                netRectType.Methods.Add(setValue);
                EngineLogger.Log("[RuntimeSmapiPatcher] Added NetRectangle.set_Value(Rectangle).");
            }

            // Ensure 'Value' property exists and references concrete getValue / setValue without breaking Cecil metadata tokens
            var valProp = netRectType.Properties.FirstOrDefault(p => p.Name == "Value");
            if (valProp == null)
            {
                valProp = new PropertyDefinition("Value", PropertyAttributes.None, rectType)
                {
                    GetMethod = getValue,
                    SetMethod = setValue
                };
                netRectType.Properties.Add(valProp);
                EngineLogger.Log("[RuntimeSmapiPatcher] Added NetRectangle.Value property definition.");
            }
            else
            {
                valProp.PropertyType = rectType;
                valProp.GetMethod = getValue;
                valProp.SetMethod = setValue;
                EngineLogger.Log("[RuntimeSmapiPatcher] Re-linked existing NetRectangle.Value property to concrete get/set methods.");
            }

            // 3. Fix get_X, get_Y, get_Width, get_Height to load fields directly via ldflda origValueFr
            var writeDelta = netRectType.Methods.FirstOrDefault(m => m.Name == "WriteDelta");
            if (writeDelta != null && writeDelta.HasBody)
            {
                var rectFields = writeDelta.Body.Instructions
                    .Where(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference fr && fr.DeclaringType.Name == "Rectangle")
                    .Select(i => (FieldReference)i.Operand)
                    .ToList();
                var xField = rectFields.FirstOrDefault(f => f.Name == "X");
                var yField = rectFields.FirstOrDefault(f => f.Name == "Y");
                var wField = rectFields.FirstOrDefault(f => f.Name == "Width");
                var hField = rectFields.FirstOrDefault(f => f.Name == "Height");

                void FixGetter(string name, FieldReference? field)
                {
                    if (field == null) return;
                    var m = netRectType.Methods.FirstOrDefault(meth => meth.Name == name);
                    if (m == null || !m.HasBody) return;
                    m.Body.Instructions.Clear();
                    m.Body.Variables.Clear();
                    m.Body.ExceptionHandlers.Clear();
                    var il = m.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldflda, origValueFr);
                    il.Emit(OpCodes.Ldfld, field);
                    il.Emit(OpCodes.Ret);
                    EngineLogger.Log($"[RuntimeSmapiPatcher] Patched NetRectangle.{name} to load field directly via origValueFr.");
                }

                FixGetter("get_X", xField);
                FixGetter("get_Y", yField);
                FixGetter("get_Width", wField);
                FixGetter("get_Height", hField);
            }

            // 4. Redirect all NetFieldBase<Rectangle, NetRectangle>::get_Value and set_Value call sites to concrete NetRectangle methods
            int replacedGet = 0;
            int replacedSet = 0;
            void PatchType(TypeDefinition t)
            {
                foreach (var m in t.Methods)
                {
                    if (m.HasBody && m.DeclaringType != netRectType)
                    {
                        for (int i = 0; i < m.Body.Instructions.Count; i++)
                        {
                            var inst = m.Body.Instructions[i];
                            if (inst.Operand is MethodReference mr)
                            {
                                if (mr.Name == "get_Value" &&
                                    mr.DeclaringType.FullName.Contains("NetFieldBase") &&
                                    mr.DeclaringType.FullName.Contains("Rectangle") &&
                                    mr.DeclaringType.FullName.Contains("NetRectangle"))
                                {
                                    inst.OpCode = OpCodes.Callvirt;
                                    inst.Operand = getValue;
                                    replacedGet++;
                                }
                                else if (mr.Name == "set_Value" &&
                                    mr.DeclaringType.FullName.Contains("NetFieldBase") &&
                                    mr.DeclaringType.FullName.Contains("Rectangle") &&
                                    mr.DeclaringType.FullName.Contains("NetRectangle"))
                                {
                                    inst.OpCode = OpCodes.Callvirt;
                                    inst.Operand = setValue;
                                    replacedSet++;
                                }
                            }
                        }
                    }
                }
                foreach (var nested in t.NestedTypes)
                    PatchType(nested);
            }

            foreach (var t in mod.Types)
                PatchType(t);

            EngineLogger.Log($"[RuntimeSmapiPatcher] Patched NetRectangle: added concrete Value getter/setter, fixed X/Y/W/H getters, redirected {replacedGet} get_Value and {replacedSet} set_Value calls.");
            return true;
        }

        private static string SavePatchedAssembly(string originalPath, byte[] patchedBytes)
        {
            // 1. Try writing in-place to originalPath
            try
            {
                string tmpFile = originalPath + ".patch_tmp";
                File.WriteAllBytes(tmpFile, patchedBytes);
                File.Move(tmpFile, originalPath, true);
                EngineLogger.Log($"[RuntimeSmapiPatcher] Successfully updated '{originalPath}' in-place ({patchedBytes.Length} bytes).");
                return originalPath;
            }
            catch (Exception ex)
            {
                EngineLogger.LogWarning($"[RuntimeSmapiPatcher] In-place write to '{originalPath}' failed ({ex.Message}). Caching to Documents/smapi-internal/...");
            }

            // 2. Fall back to Documents/smapi-internal/
            try
            {
                string internalDir = Path.Combine(GameHost.DocumentsDir, "smapi-internal");
                Directory.CreateDirectory(internalDir);
                string cachedPath = Path.Combine(internalDir, Path.GetFileName(originalPath));
                string tmpFile = cachedPath + ".patch_tmp";
                File.WriteAllBytes(tmpFile, patchedBytes);
                File.Move(tmpFile, cachedPath, true);
                EngineLogger.Log($"[RuntimeSmapiPatcher] Successfully saved patched copy to '{cachedPath}' ({patchedBytes.Length} bytes).");
                return cachedPath;
            }
            catch (Exception ex2)
            {
                EngineLogger.LogError($"[RuntimeSmapiPatcher] Failed to save patched assembly to cache: {ex2.Message}");
                return originalPath;
            }
        }

        private static bool PatchConfigureAssemblyResolver(ModuleDefinition mod)
        {
            try
            {
                var constType = mod.GetType("StardewModdingAPI.Constants");
                if (constType == null) return false;

                var cfgMethod = constType.Methods.FirstOrDefault(m => m.Name == "ConfigureAssemblyResolver");
                if (cfgMethod == null || !cfgMethod.HasBody) return false;

                if (cfgMethod.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "get_BaseDirectory"))
                {
                    EngineLogger.Log("[RuntimeSmapiPatcher] Constants.ConfigureAssemblyResolver is already patched with BaseDirectory.");
                    return false;
                }

                var tryAddDirInst = cfgMethod.Body.Instructions.FirstOrDefault(i =>
                    i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "TryAddSearchDirectory");
                if (tryAddDirInst == null || !(tryAddDirInst.Operand is MethodReference tryAddDirMethod))
                {
                    EngineLogger.LogWarning("[RuntimeSmapiPatcher] TryAddSearchDirectory not found in ConfigureAssemblyResolver.");
                    return false;
                }

                var popInst = tryAddDirInst.Next;
                if (popInst == null) return false;
                var targetInst = popInst.Next;
                if (targetInst == null) return false;

                var il = cfgMethod.Body.GetILProcessor();
                var appContextType = new TypeReference("System", "AppContext", mod, mod.TypeSystem.CoreLibrary);
                var getBaseDir = new MethodReference("get_BaseDirectory", mod.TypeSystem.String, appContextType);

                il.InsertBefore(targetInst, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(targetInst, il.Create(OpCodes.Call, getBaseDir));
                il.InsertBefore(targetInst, il.Create(OpCodes.Callvirt, tryAddDirMethod));
                il.InsertBefore(targetInst, il.Create(OpCodes.Pop));

                EngineLogger.Log("[RuntimeSmapiPatcher] Patched Constants.ConfigureAssemblyResolver to add AppContext.BaseDirectory.");
                return true;
            }
            catch (Exception ex)
            {
                EngineLogger.LogError($"[RuntimeSmapiPatcher] Failed to patch ConfigureAssemblyResolver: {ex.Message}");
                return false;
            }
        }

        private static bool PatchReferenceToInvalidMemberFinder(ModuleDefinition mod)
        {
            try
            {
                var finderType = mod.GetType("StardewModdingAPI.Framework.ModLoading.Finders.ReferenceToInvalidMemberFinder");
                if (finderType == null) return false;

                var handleMethod = finderType.Methods.FirstOrDefault(m => m.Name == "Handle");
                if (handleMethod == null || !handleMethod.HasBody) return false;

                var shouldValidate = finderType.Methods.FirstOrDefault(m => m.Name == "ShouldValidate");
                if (shouldValidate == null) return false;

                // Find the exit target: last ldc.i4.0 before ret
                var lastRet = handleMethod.Body.Instructions.LastOrDefault(i => i.OpCode == OpCodes.Ret);
                if (lastRet == null || lastRet.Previous == null) return false;
                var exitTarget = lastRet.Previous; // ldc.i4.0

                bool modified = false;

                // 1. Retarget any ShouldValidate brfalse in method validation to exitTarget instead of broken-code block (IL_02a2)
                for (int i = 0; i < handleMethod.Body.Instructions.Count; i++)
                {
                    var inst = handleMethod.Body.Instructions[i];
                    if (inst.OpCode == OpCodes.Call && inst.Operand is MethodReference mr && mr.Name == "ShouldValidate")
                    {
                        var brInst = inst.Next;
                        if (brInst != null && (brInst.OpCode == OpCodes.Brfalse || brInst.OpCode == OpCodes.Brfalse_S))
                        {
                            if (brInst.Operand is Instruction target && target != exitTarget && i > 50)
                            {
                                brInst.OpCode = OpCodes.Brfalse;
                                brInst.Operand = exitTarget;
                                modified = true;
                                EngineLogger.Log("[RuntimeSmapiPatcher] Retargeted method ShouldValidate brfalse to exitTarget.");
                            }
                        }
                    }
                }

                // 2. Insert early ShouldValidate guard before method resolution
                int shouldValidateCalls = handleMethod.Body.Instructions.Count(i =>
                    i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "ShouldValidate");
                if (shouldValidateCalls < 3)
                {
                    var isUnsupportedInst = handleMethod.Body.Instructions.FirstOrDefault(i =>
                        i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "IsUnsupported");
                    if (isUnsupportedInst != null)
                    {
                        var brAfter = isUnsupportedInst.Next;
                        if (brAfter != null && brAfter.OpCode == OpCodes.Brtrue)
                        {
                            var nextInst = brAfter.Next;
                            var ldfldMethodRef = handleMethod.Body.Instructions.FirstOrDefault(i =>
                                i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference fr && fr.Name == "methodRef")?.Operand as FieldReference;
                            var getDeclaringType = handleMethod.Body.Instructions.FirstOrDefault(i =>
                                i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "get_DeclaringType")?.Operand as MethodReference;

                            if (ldfldMethodRef != null && getDeclaringType != null && nextInst != null)
                            {
                                var il = handleMethod.Body.GetILProcessor();
                                il.InsertBefore(nextInst, il.Create(OpCodes.Ldarg_0));
                                il.InsertBefore(nextInst, il.Create(OpCodes.Ldloc_0));
                                il.InsertBefore(nextInst, il.Create(OpCodes.Ldfld, ldfldMethodRef));
                                il.InsertBefore(nextInst, il.Create(OpCodes.Callvirt, getDeclaringType));
                                il.InsertBefore(nextInst, il.Create(OpCodes.Call, shouldValidate));
                                il.InsertBefore(nextInst, il.Create(OpCodes.Brfalse, exitTarget));
                                modified = true;
                                EngineLogger.Log("[RuntimeSmapiPatcher] Patched ReferenceToInvalidMemberFinder.Handle with early ShouldValidate guard.");
                            }
                        }
                    }
                }

                return modified;
            }
            catch (Exception ex)
            {
                EngineLogger.LogError($"[RuntimeSmapiPatcher] Failed to patch ReferenceToInvalidMemberFinder: {ex.Message}");
                return false;
            }
        }

        private static bool PatchModContentManagerAndCoreAssetPropagator(ModuleDefinition mod)
        {
            bool modified = false;
            try
            {
                // 1. ModContentManager.TryGetTilesheetAssetName: return parsed AssetName directly without loading Texture2D into RAM
                var mcmType = mod.GetType("StardewModdingAPI.Framework.ContentManagers.ModContentManager");
                var tryGetMethod = mcmType?.Methods.FirstOrDefault(m => m.Name == "TryGetTilesheetAssetName");
                if (tryGetMethod != null && tryGetMethod.HasBody && tryGetMethod.Body.ExceptionHandlers.Count > 0)
                {
                    var parseInst = tryGetMethod.Body.Instructions.FirstOrDefault(i =>
                        i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr && mr.Name == "ParseAssetName");
                    if (parseInst != null && parseInst.Next != null && parseInst.Next.OpCode == OpCodes.Stloc_0)
                    {
                        var stloc0 = parseInst.Next;
                        int idx = tryGetMethod.Body.Instructions.IndexOf(stloc0);
                        while (tryGetMethod.Body.Instructions.Count > idx + 1)
                        {
                            tryGetMethod.Body.Instructions.RemoveAt(idx + 1);
                        }
                        tryGetMethod.Body.ExceptionHandlers.Clear();
                        var il = tryGetMethod.Body.GetILProcessor();
                        il.Emit(OpCodes.Ldarg_3);
                        il.Emit(OpCodes.Ldloc_0);
                        il.Emit(OpCodes.Stind_Ref);
                        il.Emit(OpCodes.Ldc_I4_1);
                        il.Emit(OpCodes.Ret);
                        modified = true;
                        EngineLogger.Log("[RuntimeSmapiPatcher] Patched ModContentManager.TryGetTilesheetAssetName to skip eager Texture2D loading.");
                    }
                }

                // 2. CoreAssetPropagator.PropagateMap & UpdateMap: only reload map for Game1.currentLocation
                var capType = mod.GetType("StardewModdingAPI.Metadata.CoreAssetPropagator");
                var sdvAsmRef = mod.AssemblyReferences.FirstOrDefault(r => r.Name == "Stardew Valley");
                if (capType != null && sdvAsmRef != null)
                {
                    var game1TypeRef = new TypeReference("StardewValley", "Game1", mod, sdvAsmRef);
                    var gameLocTypeRef = new TypeReference("StardewValley", "GameLocation", mod, sdvAsmRef);
                    var getCurrentLocRef = new MethodReference("get_currentLocation", gameLocTypeRef, game1TypeRef)
                    {
                        HasThis = false
                    };

                    var propMapMethod = capType.Methods.FirstOrDefault(m => m.Name == "PropagateMap");
                    if (propMapMethod != null && propMapMethod.HasBody &&
                        !propMapMethod.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_currentLocation"))
                    {
                        var newObjInst = propMapMethod.Body.Instructions.FirstOrDefault(i =>
                            i.OpCode == OpCodes.Newobj && i.Operand is MethodReference mr && mr.DeclaringType.Name.Contains("DisplayClass"));
                        if (newObjInst != null && newObjInst.Previous != null && newObjInst.Previous.Operand is Instruction continueTarget)
                        {
                            newObjInst.Previous.OpCode = OpCodes.Brfalse;
                            var il = propMapMethod.Body.GetILProcessor();
                            il.InsertBefore(newObjInst, il.Create(OpCodes.Ldloc_3));
                            il.InsertBefore(newObjInst, il.Create(OpCodes.Call, getCurrentLocRef));
                            il.InsertBefore(newObjInst, il.Create(OpCodes.Bne_Un, continueTarget));
                            modified = true;
                            EngineLogger.Log("[RuntimeSmapiPatcher] Patched CoreAssetPropagator.PropagateMap to skip background locations.");
                        }
                    }

                    var updateMapMethod = capType.Methods.FirstOrDefault(m => m.Name == "UpdateMap");
                    if (updateMapMethod != null && updateMapMethod.HasBody &&
                        !updateMapMethod.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_currentLocation"))
                    {
                        var clearDoorsInst = updateMapMethod.Body.Instructions.FirstOrDefault(i =>
                            i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference fr && fr.Name == "interiorDoors");
                        if (clearDoorsInst != null && clearDoorsInst.Previous != null && clearDoorsInst.Previous.OpCode == OpCodes.Ldloc_0)
                        {
                            var target = clearDoorsInst.Previous;
                            var il = updateMapMethod.Body.GetILProcessor();
                            il.InsertBefore(target, il.Create(OpCodes.Ldloc_0));
                            il.InsertBefore(target, il.Create(OpCodes.Call, getCurrentLocRef));
                            il.InsertBefore(target, il.Create(OpCodes.Beq_S, target));
                            il.InsertBefore(target, il.Create(OpCodes.Ret));
                            modified = true;
                            EngineLogger.Log("[RuntimeSmapiPatcher] Patched CoreAssetPropagator.UpdateMap to skip background locations.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                EngineLogger.LogError($"[RuntimeSmapiPatcher] Failed to patch ModContentManager/CoreAssetPropagator: {ex.Message}");
            }
            return modified;
        }

        private static bool PatchAssemblyLoaderCache(ModuleDefinition mod)
        {
            try
            {
                var alType = mod.GetType("StardewModdingAPI.Framework.ModLoading.AssemblyLoader");
                if (alType == null)
                {
                    EngineLogger.LogWarning("[RuntimeSmapiPatcher] AssemblyLoader type not found; skipping DLL cache patch.");
                    return false;
                }

                if (alType.Fields.Any(f => f.Name == "SDViOS_LoadHook"))
                {
                    EngineLogger.Log("[RuntimeSmapiPatcher] AssemblyLoader is already patched for DLL caching.");
                    return false;
                }

                var loadMethod = alType.Methods.FirstOrDefault(m => m.Name == "Load" && m.Parameters.Count == 3);
                if (loadMethod == null || !loadMethod.HasBody)
                {
                    EngineLogger.LogWarning("[RuntimeSmapiPatcher] AssemblyLoader.Load(IModMetadata, FileInfo, bool) not found.");
                    return false;
                }

                var parseResultVar = loadMethod.Body.Variables.FirstOrDefault(v =>
                    v.VariableType.FullName == "StardewModdingAPI.Framework.ModLoading.AssemblyParseResult");
                if (parseResultVar == null)
                {
                    EngineLogger.LogWarning("[RuntimeSmapiPatcher] AssemblyParseResult local variable not found in AssemblyLoader.Load.");
                    return false;
                }

                // Reuse existing CoreLib-scoped TypeReferences from AssemblyLoader.Load
                var fileInfoRef = loadMethod.Parameters[1].ParameterType; // System.IO.FileInfo
                var assemblyRef = loadMethod.ReturnType;                 // System.Reflection.Assembly
                var objRef = mod.TypeSystem.Object;
                var boolRef = mod.TypeSystem.Boolean;
                var strRef = mod.TypeSystem.String;
                var byteArrRef = new ArrayType(mod.TypeSystem.Byte);

                MethodReference? origAsmLoadBytes = null;
                Instruction? rewrittenCallInst = null;
                Instruction? unchangedCallInst = null;
                foreach (var ins in loadMethod.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "System.Reflection.Assembly")
                    {
                        if (mr.Name == "Load" && mr.Parameters.Count == 2 &&
                            mr.Parameters[0].ParameterType.FullName == "System.Byte[]")
                        {
                            origAsmLoadBytes = mr;
                            rewrittenCallInst = ins;
                        }
                        else if (mr.Name == "UnsafeLoadFrom" && mr.Parameters.Count == 1)
                        {
                            unchangedCallInst = ins;
                        }
                    }
                }

                if (rewrittenCallInst == null || unchangedCallInst == null || origAsmLoadBytes == null)
                {
                    EngineLogger.LogWarning("[RuntimeSmapiPatcher] Expected Assembly.Load / UnsafeLoadFrom calls not found in AssemblyLoader.Load.");
                    return false;
                }

                var origUnsafeLoadFrom = (MethodReference)unchangedCallInst.Operand;

                (GenericInstanceType FuncType, MethodReference InvokeMethod) CreateFuncType(params TypeReference[] typeArgs)
                {
                    var openFunc = new TypeReference("System", $"Func`{typeArgs.Length}", mod, mod.TypeSystem.CoreLibrary);
                    for (int i = 0; i < typeArgs.Length; i++)
                        openFunc.GenericParameters.Add(new GenericParameter($"T{i}", openFunc));

                    var genFunc = new GenericInstanceType(openFunc);
                    foreach (var ta in typeArgs)
                        genFunc.GenericArguments.Add(ta);

                    var invoke = new MethodReference("Invoke", openFunc.GenericParameters[^1], genFunc) { HasThis = true };
                    for (int i = 0; i < typeArgs.Length - 1; i++)
                        invoke.Parameters.Add(new ParameterDefinition(openFunc.GenericParameters[i]));

                    return (genFunc, invoke);
                }

                // 1. Add static delegate hook fields on AssemblyLoader
                var (loadHookType, loadHookInvoke) = CreateFuncType(objRef, objRef, fileInfoRef, boolRef, assemblyRef);
                var (rewrittenHookType, rewrittenHookInvoke) = CreateFuncType(byteArrRef, byteArrRef, objRef, assemblyRef);
                var (unchangedHookType, unchangedHookInvoke) = CreateFuncType(strRef, objRef, assemblyRef);
                var (completeHookType, completeHookInvoke) = CreateFuncType(objRef, assemblyRef, assemblyRef);

                var fieldAttrs = FieldAttributes.Public | FieldAttributes.Static;
                var fLoadHook = new FieldDefinition("SDViOS_LoadHook", fieldAttrs, loadHookType);
                var fRewrittenHook = new FieldDefinition("SDViOS_RewrittenHook", fieldAttrs, rewrittenHookType);
                var fUnchangedHook = new FieldDefinition("SDViOS_UnchangedHook", fieldAttrs, unchangedHookType);
                var fCompleteHook = new FieldDefinition("SDViOS_LoadCompleteHook", fieldAttrs, completeHookType);

                alType.Fields.Add(fLoadHook);
                alType.Fields.Add(fRewrittenHook);
                alType.Fields.Add(fUnchangedHook);
                alType.Fields.Add(fCompleteHook);

                // 2. Add static helper wrappers on AssemblyLoader so Load()'s control flow stays clean
                var helperAttrs = MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig;

                var mInvokeRewritten = new MethodDefinition("SDViOS_InvokeRewritten", helperAttrs, assemblyRef);
                mInvokeRewritten.Parameters.Add(new ParameterDefinition("rawAsm", ParameterAttributes.None, byteArrRef));
                mInvokeRewritten.Parameters.Add(new ParameterDefinition("rawPdb", ParameterAttributes.None, byteArrRef));
                mInvokeRewritten.Parameters.Add(new ParameterDefinition("parseResult", ParameterAttributes.None, objRef));
                {
                    var ilR = mInvokeRewritten.Body.GetILProcessor();
                    var lblFallback = ilR.Create(OpCodes.Ldarg_0);
                    ilR.Emit(OpCodes.Ldsfld, fRewrittenHook);
                    ilR.Emit(OpCodes.Brfalse_S, lblFallback);
                    ilR.Emit(OpCodes.Ldsfld, fRewrittenHook);
                    ilR.Emit(OpCodes.Ldarg_0);
                    ilR.Emit(OpCodes.Ldarg_1);
                    ilR.Emit(OpCodes.Ldarg_2);
                    ilR.Emit(OpCodes.Callvirt, rewrittenHookInvoke);
                    ilR.Emit(OpCodes.Ret);
                    ilR.Append(lblFallback);
                    ilR.Emit(OpCodes.Ldarg_1);
                    ilR.Emit(OpCodes.Call, origAsmLoadBytes);
                    ilR.Emit(OpCodes.Ret);
                }
                alType.Methods.Add(mInvokeRewritten);

                var mInvokeUnchanged = new MethodDefinition("SDViOS_InvokeUnchanged", helperAttrs, assemblyRef);
                mInvokeUnchanged.Parameters.Add(new ParameterDefinition("path", ParameterAttributes.None, strRef));
                mInvokeUnchanged.Parameters.Add(new ParameterDefinition("parseResult", ParameterAttributes.None, objRef));
                {
                    var ilU = mInvokeUnchanged.Body.GetILProcessor();
                    var lblFallback = ilU.Create(OpCodes.Ldarg_0);
                    ilU.Emit(OpCodes.Ldsfld, fUnchangedHook);
                    ilU.Emit(OpCodes.Brfalse_S, lblFallback);
                    ilU.Emit(OpCodes.Ldsfld, fUnchangedHook);
                    ilU.Emit(OpCodes.Ldarg_0);
                    ilU.Emit(OpCodes.Ldarg_1);
                    ilU.Emit(OpCodes.Callvirt, unchangedHookInvoke);
                    ilU.Emit(OpCodes.Ret);
                    ilU.Append(lblFallback);
                    ilU.Emit(OpCodes.Call, origUnsafeLoadFrom);
                    ilU.Emit(OpCodes.Ret);
                }
                alType.Methods.Add(mInvokeUnchanged);

                var mInvokeComplete = new MethodDefinition("SDViOS_InvokeLoadComplete", helperAttrs, assemblyRef);
                mInvokeComplete.Parameters.Add(new ParameterDefinition("mod", ParameterAttributes.None, objRef));
                mInvokeComplete.Parameters.Add(new ParameterDefinition("result", ParameterAttributes.None, assemblyRef));
                {
                    var ilC = mInvokeComplete.Body.GetILProcessor();
                    var lblFallback = ilC.Create(OpCodes.Ldarg_1);
                    ilC.Emit(OpCodes.Ldsfld, fCompleteHook);
                    ilC.Emit(OpCodes.Brfalse_S, lblFallback);
                    ilC.Emit(OpCodes.Ldsfld, fCompleteHook);
                    ilC.Emit(OpCodes.Ldarg_0);
                    ilC.Emit(OpCodes.Ldarg_1);
                    ilC.Emit(OpCodes.Callvirt, completeHookInvoke);
                    ilC.Emit(OpCodes.Ret);
                    ilC.Append(lblFallback);
                    ilC.Emit(OpCodes.Ret);
                }
                alType.Methods.Add(mInvokeComplete);

                // 3. Patch AssemblyLoader.Load: simplify short branches before editing IL
                loadMethod.Body.SimplifyMacros();
                var il = loadMethod.Body.GetILProcessor();
                var cachedAsmVar = new VariableDefinition(assemblyRef);
                loadMethod.Body.Variables.Add(cachedAsmVar);
                loadMethod.Body.InitLocals = true;

                // 3a. Prologue: if (SDViOS_LoadHook != null) { cachedAsm = SDViOS_LoadHook(this, mod, assemblyFile, assumeCompatible); if (cachedAsm != null) return cachedAsm; }
                var origStart = loadMethod.Body.Instructions[0];
                il.InsertBefore(origStart, il.Create(OpCodes.Ldsfld, fLoadHook));
                il.InsertBefore(origStart, il.Create(OpCodes.Brfalse, origStart));
                il.InsertBefore(origStart, il.Create(OpCodes.Ldsfld, fLoadHook));
                il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_2));
                il.InsertBefore(origStart, il.Create(OpCodes.Ldarg_3));
                il.InsertBefore(origStart, il.Create(OpCodes.Callvirt, loadHookInvoke));
                il.InsertBefore(origStart, il.Create(OpCodes.Dup));
                il.InsertBefore(origStart, il.Create(OpCodes.Stloc, cachedAsmVar));
                il.InsertBefore(origStart, il.Create(OpCodes.Brfalse, origStart));
                il.InsertBefore(origStart, il.Create(OpCodes.Ldloc, cachedAsmVar));
                il.InsertBefore(origStart, il.Create(OpCodes.Ret));

                // 3b. Redirect rewritten Assembly.Load(byte[], byte[]) -> SDViOS_InvokeRewritten(byte[], byte[], parseResult)
                il.InsertBefore(rewrittenCallInst, il.Create(OpCodes.Ldloc, parseResultVar));
                rewrittenCallInst.Operand = mInvokeRewritten;

                // 3c. Redirect unchanged Assembly.UnsafeLoadFrom(string) -> SDViOS_InvokeUnchanged(string, parseResult)
                il.InsertBefore(unchangedCallInst, il.Create(OpCodes.Ldloc, parseResultVar));
                unchangedCallInst.Operand = mInvokeUnchanged;

                // 3d. Wrap final return value with SDViOS_InvokeLoadComplete(mod, lastLoaded)
                var finalRet = loadMethod.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                il.InsertBefore(finalRet, il.Create(OpCodes.Stloc, cachedAsmVar));
                il.InsertBefore(finalRet, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(finalRet, il.Create(OpCodes.Ldloc, cachedAsmVar));
                il.InsertBefore(finalRet, il.Create(OpCodes.Call, mInvokeComplete));

                loadMethod.Body.OptimizeMacros();

                EngineLogger.Log("[RuntimeSmapiPatcher] Patched AssemblyLoader.Load with persistent rewritten-assembly cache hooks.");
                return true;
            }
            catch (Exception ex)
            {
                EngineLogger.LogError($"[RuntimeSmapiPatcher] Failed to patch AssemblyLoader cache hooks: {ex.Message}");
                return false;
            }
        }

        public static void EnsureModsPatched(string modsDir)
        {
            if (string.IsNullOrEmpty(modsDir) || !Directory.Exists(modsDir))
                return;

            try
            {
                string[] candidates = Directory.GetFiles(modsDir, "SpaceCore.dll", SearchOption.AllDirectories);
                foreach (var spaceCorePath in candidates)
                {
                    try
                    {
                        var resolver = CreateResolver(spaceCorePath);
                        var readerParams = new ReaderParameters { AssemblyResolver = resolver, ReadWrite = true };
                        using var asm = AssemblyDefinition.ReadAssembly(spaceCorePath, readerParams);
                        var spaceCoreType = asm.MainModule.GetType("SpaceCore.SpaceCore");
                        var gather = spaceCoreType?.Methods.FirstOrDefault(m => m.Name == "GatherLocals");
                        if (gather != null && gather.HasBody && gather.Body.Instructions.Count > 0)
                        {
                            if (gather.Body.Instructions[0].OpCode != OpCodes.Ret)
                            {
                                var il = gather.Body.GetILProcessor();
                                var first = gather.Body.Instructions[0];
                                il.InsertBefore(first, Instruction.Create(OpCodes.Ret));
                                asm.Write();
                                EngineLogger.Log($"[RuntimeSmapiPatcher] Successfully patched SpaceCore.GatherLocals in '{spaceCorePath}' for iOS compatibility.");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        EngineLogger.LogWarning($"[RuntimeSmapiPatcher] Could not patch SpaceCore at '{spaceCorePath}': {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                EngineLogger.LogWarning($"[RuntimeSmapiPatcher] EnsureModsPatched warning: {ex.Message}");
            }
        }
    }
}
