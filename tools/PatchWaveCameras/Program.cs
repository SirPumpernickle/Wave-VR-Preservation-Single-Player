using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: WaveClientPatcher [--restore] <path-to-Assembly-CSharp.dll> [...]");
    return 1;
}

bool restoreMode = args.Any(a => string.Equals(a, "--restore", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "-restore", StringComparison.OrdinalIgnoreCase));
var targetPaths = args.Where(a => !string.Equals(a, "--restore", StringComparison.OrdinalIgnoreCase) && !string.Equals(a, "-restore", StringComparison.OrdinalIgnoreCase)).ToList();
if (targetPaths.Count == 0)
{
    Console.Error.WriteLine("Usage: WaveClientPatcher [--restore] <path-to-Assembly-CSharp.dll> [...]");
    return 1;
}

if (restoreMode)
{
    foreach (var dllPath in targetPaths)
    {
        string backupPath = dllPath + ".orig.bak";
        if (!File.Exists(backupPath))
        {
            Console.Error.WriteLine($"  ERROR: Backup not found: {backupPath}");
            return 1;
        }
        File.Copy(backupPath, dllPath, overwrite: true);
        Console.WriteLine($"  Restored original assembly from {backupPath} -> {dllPath}");
    }
    return 0;
}

foreach (var dllPath in targetPaths)
{
    Console.WriteLine($"=== Patching: {dllPath} ===");
    if (!File.Exists(dllPath))
    {
        Console.Error.WriteLine($"  ERROR: File not found: {dllPath}");
        return 1;
    }

    string backupPath = dllPath + ".orig.bak";
    if (!File.Exists(backupPath))
    {
        File.Copy(dllPath, backupPath);
        Console.WriteLine($"  Created backup: {backupPath}");
    }
    else
    {
        Console.WriteLine($"  Backup exists: {backupPath} (patching from clean backup)");
    }

    string managedDir = Path.GetDirectoryName(dllPath)!;
    var resolver = new DefaultAssemblyResolver();
    resolver.AddSearchDirectory(managedDir);

    var readerParams = new ReaderParameters
    {
        AssemblyResolver = resolver,
        ReadWrite = false,
        InMemory = true
    };

    using var asm = AssemblyDefinition.ReadAssembly(backupPath, readerParams);
    var module = asm.MainModule;

    var apc = module.Types.FirstOrDefault(t => t.Name == "AbstractPlayerController");
    var initCams = apc?.Methods.FirstOrDefault(m => m.Name == "InitializeLocalPlayerCameras");

    int ovHdrIdx = -1;
    if (initCams is not null && initCams.HasBody)
    {
        for (int i = 0; i < initCams.Body.Instructions.Count - 2; i++)
        {
            if (initCams.Body.Instructions[i].Operand is MethodReference mr && mr.Name == "get_OverrideEnableHDR" &&
                (initCams.Body.Instructions[i + 1].OpCode == OpCodes.Brfalse || initCams.Body.Instructions[i + 1].OpCode == OpCodes.Brfalse_S))
            {
                ovHdrIdx = i;
                break;
            }
        }
    }

    if (apc is not null && initCams is not null && initCams.HasBody && ovHdrIdx >= 1)
    {
        // Grab existing field and method references already used in AbstractPlayerController
        var eyeCameraField = apc.Fields.First(f => f.Name == "m_eyeCamera");
        var farCameraField = apc.Fields.First(f => f.Name == "m_farCamera");

        MethodReference? setClearFlagsRef = null;
        MethodReference? setAllowHdrRef = null;
        MethodReference? getEnableHdrRef = null;
        MethodReference? getCurrentSceneSettingsRef = null;
        MethodReference? opInequalityRef = null;

        foreach (var m in apc.Methods.Where(m => m.HasBody))
        {
            foreach (var ins in m.Body.Instructions)
            {
                if (ins.Operand is MethodReference mr)
                {
                    if (mr.Name == "set_clearFlags" && mr.DeclaringType.Name == "Camera")
                        setClearFlagsRef ??= mr;
                    if (mr.Name == "set_allowHDR" && mr.DeclaringType.Name == "Camera")
                        setAllowHdrRef ??= mr;
                    if (mr.Name == "get_EnableHDR" && mr.DeclaringType.Name == "SceneSettings")
                        getEnableHdrRef ??= mr;
                    if (mr.Name == "get_CurrentSceneSettings" && mr.DeclaringType.Name == "SceneSettings")
                        getCurrentSceneSettingsRef ??= mr;
                    if (mr.Name == "op_Inequality" && mr.DeclaringType.Name == "Object")
                        opInequalityRef ??= mr;
                }
            }
        }

        if (setClearFlagsRef is null || setAllowHdrRef is null || getEnableHdrRef is null ||
            getCurrentSceneSettingsRef is null || opInequalityRef is null)
        {
            Console.Error.WriteLine($"  ERROR: Missing refs: setClearFlags={setClearFlagsRef != null}, setAllowHdr={setAllowHdrRef != null}, getEnableHdr={getEnableHdrRef != null}, getCurrentSS={getCurrentSceneSettingsRef != null}, opIneq={opInequalityRef != null}");
            return 1;
        }

        // Verify CameraClearFlags values from resolved parameter type
        var clearFlagsType = setClearFlagsRef.Parameters[0].ParameterType.Resolve();
        int skyboxVal = (int)clearFlagsType.Fields.First(f => f.Name == "Skybox").Constant;
        int depthVal = (int)clearFlagsType.Fields.First(f => f.Name == "Depth").Constant;
        Console.WriteLine($"  Verified CameraClearFlags: Skybox={skyboxVal}, Depth={depthVal}");

        var il = initCams.Body.GetILProcessor();
        var instrs = initCams.Body.Instructions;

        // --- PATCH 1: Remove `if (SceneSettings.CurrentSceneSettings.OverrideEnableHDR)` guard ---
        instrs[ovHdrIdx - 1].OpCode = OpCodes.Nop;
        instrs[ovHdrIdx - 1].Operand = null;
        instrs[ovHdrIdx].OpCode = OpCodes.Nop;
        instrs[ovHdrIdx].Operand = null;
        instrs[ovHdrIdx + 1].OpCode = OpCodes.Nop;
        instrs[ovHdrIdx + 1].Operand = null;
        Console.WriteLine("  [Patch 1] Removed OverrideEnableHDR guard so allowHDR always resets to SceneSettings.EnableHDR.");

        // --- PATCH 2: Inside `if (m_farCamera != null)` ---
        int useFarIdx = -1;
        for (int i = 0; i < instrs.Count - 2; i++)
        {
            if (instrs[i].Operand is MethodReference mr && mr.Name == "get_ShouldUseFarCamera" &&
                (instrs[i + 1].OpCode == OpCodes.Brfalse || instrs[i + 1].OpCode == OpCodes.Brfalse_S))
            {
                useFarIdx = i;
                break;
            }
        }
        if (useFarIdx < 0)
        {
            Console.Error.WriteLine("  ERROR: Could not locate get_ShouldUseFarCamera branch.");
            return 1;
        }

        Instruction? trueBranchSetEnabled = null;
        for (int i = useFarIdx + 2; i < instrs.Count; i++)
        {
            if (instrs[i].Operand is MethodReference mr && mr.Name == "set_enabled")
            {
                trueBranchSetEnabled = instrs[i];
                break;
            }
        }

        Instruction falseBranchStart = (Instruction)instrs[useFarIdx + 1].Operand;
        int falseStartIdx = instrs.IndexOf(falseBranchStart);
        Instruction? falseBranchSetEnabled = null;
        for (int i = falseStartIdx; i < instrs.Count; i++)
        {
            if (instrs[i].Operand is MethodReference mr && mr.Name == "set_enabled")
            {
                falseBranchSetEnabled = instrs[i];
                break;
            }
        }

        if (trueBranchSetEnabled is null || falseBranchSetEnabled is null)
        {
            Console.Error.WriteLine("  ERROR: Could not locate set_enabled in ShouldUseFarCamera branches.");
            return 1;
        }

        var afterTrueSkip = trueBranchSetEnabled.Next;
        var truePatch = new List<Instruction>
        {
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, farCameraField),
            il.Create(OpCodes.Call, getCurrentSceneSettingsRef),
            il.Create(OpCodes.Callvirt, getEnableHdrRef),
            il.Create(OpCodes.Callvirt, setAllowHdrRef),

            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, eyeCameraField),
            il.Create(OpCodes.Ldnull),
            il.Create(OpCodes.Call, opInequalityRef),
            il.Create(OpCodes.Brfalse, afterTrueSkip),

            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, eyeCameraField),
            il.Create(OpCodes.Ldc_I4, depthVal),
            il.Create(OpCodes.Callvirt, setClearFlagsRef),
        };
        foreach (var ins in truePatch)
            il.InsertBefore(afterTrueSkip, ins);

        var afterFalseSkip = falseBranchSetEnabled.Next;
        var falsePatch = new List<Instruction>
        {
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, eyeCameraField),
            il.Create(OpCodes.Ldnull),
            il.Create(OpCodes.Call, opInequalityRef),
            il.Create(OpCodes.Brfalse, afterFalseSkip),

            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldfld, eyeCameraField),
            il.Create(OpCodes.Ldc_I4, skyboxVal),
            il.Create(OpCodes.Callvirt, setClearFlagsRef),
        };
        foreach (var ins in falsePatch)
            il.InsertBefore(afterFalseSkip, ins);

        foreach (var ins in initCams.Body.Instructions)
        {
            if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
            else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
            else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
            else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
            else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
            else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
        }

        Console.WriteLine("  [Patch 2] Added m_farCamera.allowHDR sync + m_eyeCamera.clearFlags (Depth / Skybox).");
    }
    else
    {
        Console.WriteLine("  [Patch 1/2] Skipped (this build does not have the 2019/2020 OverrideEnableHDR camera regression).");
    }

    // --- PATCH 3: Point PolyClient.BASE_URL from https://poly.googleapis.com to http://127.0.0.1:4547 ---
    // Unity 2018.4's UnityTLS (mbedTLS) ignores the Windows Root certificate store and rejects self-signed
    // HTTPS certs with Curl error 51 (UNITYTLS_X509VERIFY_FLAG_NOT_TRUSTED). Using local HTTP avoids TLS,
    // hosts-file edits, and Administrator privileges completely.
    var polyClient = module.Types.FirstOrDefault(t => t.FullName == "PolyToolkitInternal.api_clients.poly_client.PolyClient");
    if (polyClient is not null)
    {
        int replaced = 0;
        foreach (var m in polyClient.Methods.Where(m => m.HasBody))
        {
            foreach (var ins in m.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldstr &&
                    ins.Operand is string s &&
                    string.Equals(s, "https://poly.googleapis.com", StringComparison.OrdinalIgnoreCase))
                {
                    ins.Operand = "http://127.0.0.1:4547";
                    replaced++;
                }
            }
        }
        Console.WriteLine($"  [Patch 3] Redirected PolyClient.BASE_URL -> http://127.0.0.1:4547 ({replaced} occurrence(s)).");
    }
    else
    {
        Console.WriteLine("  [Patch 3] PolyClient not found in this build (skipped).");
    }

    // --- PATCH 4: Fix TutorialWaitForTrackLoadedBehaviour when m_targetTrackIndex points to a Blank Song Clip ---
    // If the alphabetically-last local song pack has fewer tracks than the hardcoded m_targetTrackIndex,
    // DJStation leaves that slot as SongData.Empty (FileHash == null), causing ArgumentNullException and
    // hanging the DJ deck on "Loading". Automatically fall back to the first populated track slot
    // (preferring slot 0 for LeftDeck and slot 1 for RightDeck).
    var tutTrackType = module.Types.FirstOrDefault(t => t.Name == "TutorialWaitForTrackLoadedBehaviour");
    var tutUpdate = tutTrackType?.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
    var djStationType = module.Types.FirstOrDefault(t => t.Name == "DJStation");
    var audioClipType = module.Types.FirstOrDefault(t => t.Name == "InteractiveTranslatableAudioClip");
    var songDataType = module.Types.FirstOrDefault(t => t.Name == "SongData");
    var djDeckType = module.Types.FirstOrDefault(t => t.Name == "InteractiveDJDeck");

    if (tutTrackType is not null && tutUpdate is not null && djStationType is not null &&
        audioClipType is not null && songDataType is not null && djDeckType is not null)
    {
        var djInstanceField = djStationType.Fields.FirstOrDefault(f => f.Name == "Instance");
        var getClipMethod = djStationType.Methods.FirstOrDefault(m => m.Name == "GetAudioClipByIndex");
        var getSongDataMethod = audioClipType.Methods.FirstOrDefault(m => m.Name == "get_SongData");
        var fileHashField = songDataType.Fields.FirstOrDefault(f => f.Name == "FileHash");
        var targetTrackIdxField = tutTrackType.Fields.FirstOrDefault(f => f.Name == "m_targetTrackIndex");
        var targetDeckField = tutTrackType.Fields.FirstOrDefault(f => f.Name == "m_targetDeck");
        var sourceClipField = tutTrackType.Fields.FirstOrDefault(f => f.Name == "m_sourceClip");
        var getDeckIdMethod = djDeckType.Methods.FirstOrDefault(m => m.Name == "get_ID");

        MethodReference? unityObjOpIneq = null;
        foreach (var ins in tutUpdate.Body.Instructions)
        {
            if (ins.Operand is MethodReference mr && mr.Name == "op_Inequality" && mr.DeclaringType.Name == "Object")
            {
                unityObjOpIneq = mr;
                break;
            }
        }

        // Locate `ldarg.0; ldsfld DJStation::Instance; ldarg.0; ldfld m_targetTrackIndex; callvirt GetAudioClipByIndex; stfld m_sourceClip`
        var uInstrs = tutUpdate.Body.Instructions;
        int assignStartIdx = -1;
        for (int i = 0; i <= uInstrs.Count - 6; i++)
        {
            if (uInstrs[i].OpCode == OpCodes.Ldarg_0 &&
                uInstrs[i + 1].OpCode == OpCodes.Ldsfld && uInstrs[i + 1].Operand is FieldReference f1 && f1.Name == "Instance" &&
                uInstrs[i + 2].OpCode == OpCodes.Ldarg_0 &&
                uInstrs[i + 3].OpCode == OpCodes.Ldfld && uInstrs[i + 3].Operand is FieldReference f2 && f2.Name == "m_targetTrackIndex" &&
                uInstrs[i + 4].Operand is MethodReference m1 && m1.Name == "GetAudioClipByIndex" &&
                uInstrs[i + 5].OpCode == OpCodes.Stfld && uInstrs[i + 5].Operand is FieldReference f3 && f3.Name == "m_sourceClip")
            {
                assignStartIdx = i;
                break;
            }
        }

        if (djInstanceField is not null && getClipMethod is not null && getSongDataMethod is not null &&
            fileHashField is not null && targetTrackIdxField is not null && targetDeckField is not null &&
            sourceClipField is not null && getDeckIdMethod is not null && unityObjOpIneq is not null &&
            assignStartIdx >= 0)
        {
            var helper = new MethodDefinition(
                "EnsureValidTutorialTrackIndex",
                MethodAttributes.Private | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            helper.Body.InitLocals = true;

            var locClip = new VariableDefinition(audioClipType); // V_0
            var locPref = new VariableDefinition(module.TypeSystem.Int32); // V_1
            var locIdx = new VariableDefinition(module.TypeSystem.Int32); // V_2
            var locCand = new VariableDefinition(audioClipType); // V_3
            helper.Body.Variables.Add(locClip);
            helper.Body.Variables.Add(locPref);
            helper.Body.Variables.Add(locIdx);
            helper.Body.Variables.Add(locCand);

            var hil = helper.Body.GetILProcessor();
            var lblNeedFallback = hil.Create(OpCodes.Nop);
            var lblPrefZero = hil.Create(OpCodes.Ldc_I4_0);
            var lblStorePref = hil.Create(OpCodes.Stloc, locPref);
            var lblLoop1Cond = hil.Create(OpCodes.Ldloc, locIdx);
            var lblLoop1Body = hil.Create(OpCodes.Ldsfld, djInstanceField);
            var lblLoop1Next = hil.Create(OpCodes.Ldloc, locIdx);
            var lblLoop2Init = hil.Create(OpCodes.Ldc_I4_0);
            var lblLoop2Cond = hil.Create(OpCodes.Ldloc, locIdx);
            var lblLoop2Body = hil.Create(OpCodes.Ldsfld, djInstanceField);
            var lblLoop2Next = hil.Create(OpCodes.Ldloc, locIdx);
            var lblRet = hil.Create(OpCodes.Ret);

            // clip = DJStation.Instance.GetAudioClipByIndex(m_targetTrackIndex);
            hil.Append(hil.Create(OpCodes.Ldsfld, djInstanceField));
            hil.Append(hil.Create(OpCodes.Ldarg_0));
            hil.Append(hil.Create(OpCodes.Ldfld, targetTrackIdxField));
            hil.Append(hil.Create(OpCodes.Callvirt, getClipMethod));
            hil.Append(hil.Create(OpCodes.Stloc, locClip));

            // if (clip != null && clip.SongData != null && clip.SongData.FileHash != null) return;
            hil.Append(hil.Create(OpCodes.Ldloc, locClip));
            hil.Append(hil.Create(OpCodes.Ldnull));
            hil.Append(hil.Create(OpCodes.Call, unityObjOpIneq));
            hil.Append(hil.Create(OpCodes.Brfalse, lblNeedFallback));

            hil.Append(hil.Create(OpCodes.Ldloc, locClip));
            hil.Append(hil.Create(OpCodes.Callvirt, getSongDataMethod));
            hil.Append(hil.Create(OpCodes.Brfalse, lblNeedFallback));

            hil.Append(hil.Create(OpCodes.Ldloc, locClip));
            hil.Append(hil.Create(OpCodes.Callvirt, getSongDataMethod));
            hil.Append(hil.Create(OpCodes.Ldfld, fileHashField));
            hil.Append(hil.Create(OpCodes.Brfalse, lblNeedFallback));
            hil.Append(hil.Create(OpCodes.Ret));

            // int pref = (m_targetDeck != null && m_targetDeck.ID > 0) ? 1 : 0;
            hil.Append(lblNeedFallback);
            hil.Append(hil.Create(OpCodes.Ldarg_0));
            hil.Append(hil.Create(OpCodes.Ldfld, targetDeckField));
            hil.Append(hil.Create(OpCodes.Ldnull));
            hil.Append(hil.Create(OpCodes.Call, unityObjOpIneq));
            hil.Append(hil.Create(OpCodes.Brfalse, lblPrefZero));
            hil.Append(hil.Create(OpCodes.Ldarg_0));
            hil.Append(hil.Create(OpCodes.Ldfld, targetDeckField));
            hil.Append(hil.Create(OpCodes.Callvirt, getDeckIdMethod));
            hil.Append(hil.Create(OpCodes.Ldc_I4_0));
            hil.Append(hil.Create(OpCodes.Ble, lblPrefZero));
            hil.Append(hil.Create(OpCodes.Ldc_I4_1));
            hil.Append(hil.Create(OpCodes.Br, lblStorePref));
            hil.Append(lblPrefZero);
            hil.Append(lblStorePref);

            // for (int i = pref; i < 66; i++)
            hil.Append(hil.Create(OpCodes.Ldloc, locPref));
            hil.Append(hil.Create(OpCodes.Stloc, locIdx));
            hil.Append(hil.Create(OpCodes.Br, lblLoop1Cond));

            hil.Append(lblLoop1Body);
            hil.Append(hil.Create(OpCodes.Ldloc, locIdx));
            hil.Append(hil.Create(OpCodes.Callvirt, getClipMethod));
            hil.Append(hil.Create(OpCodes.Stloc, locCand));
            hil.Append(hil.Create(OpCodes.Ldloc, locCand));
            hil.Append(hil.Create(OpCodes.Ldnull));
            hil.Append(hil.Create(OpCodes.Call, unityObjOpIneq));
            hil.Append(hil.Create(OpCodes.Brfalse, lblLoop1Next));
            hil.Append(hil.Create(OpCodes.Ldloc, locCand));
            hil.Append(hil.Create(OpCodes.Callvirt, getSongDataMethod));
            hil.Append(hil.Create(OpCodes.Brfalse, lblLoop1Next));
            hil.Append(hil.Create(OpCodes.Ldloc, locCand));
            hil.Append(hil.Create(OpCodes.Callvirt, getSongDataMethod));
            hil.Append(hil.Create(OpCodes.Ldfld, fileHashField));
            hil.Append(hil.Create(OpCodes.Brfalse, lblLoop1Next));
            hil.Append(hil.Create(OpCodes.Ldarg_0));
            hil.Append(hil.Create(OpCodes.Ldloc, locIdx));
            hil.Append(hil.Create(OpCodes.Stfld, targetTrackIdxField));
            hil.Append(hil.Create(OpCodes.Ret));

            hil.Append(lblLoop1Next);
            hil.Append(hil.Create(OpCodes.Ldc_I4_1));
            hil.Append(hil.Create(OpCodes.Add));
            hil.Append(hil.Create(OpCodes.Stloc, locIdx));

            hil.Append(lblLoop1Cond);
            hil.Append(hil.Create(OpCodes.Ldc_I4, 66));
            hil.Append(hil.Create(OpCodes.Blt, lblLoop1Body));

            // for (int i = 0; i < pref; i++)
            hil.Append(lblLoop2Init);
            hil.Append(hil.Create(OpCodes.Stloc, locIdx));
            hil.Append(hil.Create(OpCodes.Br, lblLoop2Cond));

            hil.Append(lblLoop2Body);
            hil.Append(hil.Create(OpCodes.Ldloc, locIdx));
            hil.Append(hil.Create(OpCodes.Callvirt, getClipMethod));
            hil.Append(hil.Create(OpCodes.Stloc, locCand));
            hil.Append(hil.Create(OpCodes.Ldloc, locCand));
            hil.Append(hil.Create(OpCodes.Ldnull));
            hil.Append(hil.Create(OpCodes.Call, unityObjOpIneq));
            hil.Append(hil.Create(OpCodes.Brfalse, lblLoop2Next));
            hil.Append(hil.Create(OpCodes.Ldloc, locCand));
            hil.Append(hil.Create(OpCodes.Callvirt, getSongDataMethod));
            hil.Append(hil.Create(OpCodes.Brfalse, lblLoop2Next));
            hil.Append(hil.Create(OpCodes.Ldloc, locCand));
            hil.Append(hil.Create(OpCodes.Callvirt, getSongDataMethod));
            hil.Append(hil.Create(OpCodes.Ldfld, fileHashField));
            hil.Append(hil.Create(OpCodes.Brfalse, lblLoop2Next));
            hil.Append(hil.Create(OpCodes.Ldarg_0));
            hil.Append(hil.Create(OpCodes.Ldloc, locIdx));
            hil.Append(hil.Create(OpCodes.Stfld, targetTrackIdxField));
            hil.Append(hil.Create(OpCodes.Ret));

            hil.Append(lblLoop2Next);
            hil.Append(hil.Create(OpCodes.Ldc_I4_1));
            hil.Append(hil.Create(OpCodes.Add));
            hil.Append(hil.Create(OpCodes.Stloc, locIdx));

            hil.Append(lblLoop2Cond);
            hil.Append(hil.Create(OpCodes.Ldloc, locPref));
            hil.Append(hil.Create(OpCodes.Blt, lblLoop2Body));
            hil.Append(lblRet);

            tutTrackType.Methods.Add(helper);

            var uil = tutUpdate.Body.GetILProcessor();
            var anchor = uInstrs[assignStartIdx];
            var callLdArg = uil.Create(OpCodes.Ldarg_0);
            var callHelper = uil.Create(OpCodes.Call, helper);
            uil.InsertBefore(anchor, callLdArg);
            uil.InsertBefore(anchor, callHelper);

            // Redirect any branch targeting anchor to callLdArg, and widen short branches safely
            foreach (var ins in tutUpdate.Body.Instructions)
            {
                if (ins.Operand == anchor)
                    ins.Operand = callLdArg;
                if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
                else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
                else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
                else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
                else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
                else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
            }

            Console.WriteLine("  [Patch 4] Added DJ tutorial Blank-Song-Clip fallback (EnsureValidTutorialTrackIndex).");
        }
        else
        {
            Console.WriteLine("  [Patch 4] Skipped (TutorialWaitForTrackLoadedBehaviour pattern did not match).");
        }
    }
    else
    {
        Console.WriteLine("  [Patch 4] TutorialWaitForTrackLoadedBehaviour not present in this build (skipped).");
    }

    // --- PATCH 5: Fix Wave 0.13.0 (2018Nov1) LevelHelper forgetting to assign m_associatedSchwiftyEvent ---
    // In 2018Nov1, JoinPerformanceRoutine clears `m_associatedSchwiftyEvent = null;` and LoadSchwiftyEvent
    // stores `context.LoadedEvent = foundEvent;`, but never assigns `m_associatedSchwiftyEvent = context.LoadedEvent;`.
    // As a result, SpawnLocalPlayer and DJStation always see GetRoomOwnerIDs(null) == empty in public venues
    // like Ready Player One (RP1), spawning the player on the dance floor with dummy audio clips.
    var levelHelperType = module.Types.FirstOrDefault(t => t.Name == "LevelHelper");
    var assocEventField = levelHelperType?.Fields.FirstOrDefault(f => f.Name == "m_associatedSchwiftyEvent");
    if (levelHelperType is not null && assocEventField is not null)
    {
        bool hasNonNullAssocAssign = false;
        foreach (var t in new[] { levelHelperType }.Concat(levelHelperType.NestedTypes))
        {
            foreach (var m in t.Methods.Where(m => m.HasBody))
            {
                var ins = m.Body.Instructions;
                for (int i = 0; i < ins.Count; i++)
                {
                    if (ins[i].OpCode == OpCodes.Stfld &&
                        ins[i].Operand is FieldReference fr &&
                        fr.Name == "m_associatedSchwiftyEvent" &&
                        (i == 0 || ins[i - 1].OpCode != OpCodes.Ldnull))
                    {
                        hasNonNullAssocAssign = true;
                        break;
                    }
                }
            }
        }

        if (!hasNonNullAssocAssign)
        {
            bool patched = false;
            foreach (var nt in levelHelperType.NestedTypes)
            {
                if (!nt.Name.Contains("LoadSchwiftyEvent", StringComparison.Ordinal))
                    continue;
                var moveNext = nt.Methods.FirstOrDefault(m => m.Name == "MoveNext" && m.HasBody);
                var thisField = nt.Fields.FirstOrDefault(f => f.Name == "$this" || f.FieldType.Name == "LevelHelper");
                var contextField = nt.Fields.FirstOrDefault(f => f.Name == "context");
                if (moveNext is null || thisField is null || contextField is null)
                    continue;

                var mInstrs = moveNext.Body.Instructions;
                Instruction? stLoadedEvent = null;
                FieldReference? loadedEventFieldRef = null;
                foreach (var ins in mInstrs)
                {
                    if (ins.OpCode == OpCodes.Stfld &&
                        ins.Operand is FieldReference fr &&
                        fr.Name == "LoadedEvent")
                    {
                        stLoadedEvent = ins;
                        loadedEventFieldRef = fr;
                        break;
                    }
                }

                if (stLoadedEvent is not null && loadedEventFieldRef is not null)
                {
                    var lil = moveNext.Body.GetILProcessor();
                    var nextAfter = stLoadedEvent.Next;
                    var patchIns = new[]
                    {
                        lil.Create(OpCodes.Ldarg_0),
                        lil.Create(OpCodes.Ldfld, thisField),
                        lil.Create(OpCodes.Ldarg_0),
                        lil.Create(OpCodes.Ldfld, contextField),
                        lil.Create(OpCodes.Ldfld, loadedEventFieldRef),
                        lil.Create(OpCodes.Stfld, assocEventField)
                    };
                    foreach (var p in patchIns)
                        lil.InsertBefore(nextAfter, p);

                    foreach (var ins in moveNext.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
                        else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
                        else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
                        else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
                        else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
                        else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
                    }

                    patched = true;
                    Console.WriteLine("  [Patch 5] Fixed LevelHelper.LoadSchwiftyEvent to assign m_associatedSchwiftyEvent = context.LoadedEvent.");
                    break;
                }
            }
            if (!patched)
                Console.WriteLine("  [Patch 5] Skipped (LoadSchwiftyEvent iterator pattern did not match).");
        }
        else
        {
            Console.WriteLine("  [Patch 5] Skipped (LevelHelper already assigns m_associatedSchwiftyEvent).");
        }
    }

    // --- PATCH 6: Fix GratefulDead prototype scene in 2018Jun4 where m_cutSceneToPlay was left null ---
    // In 2018Jun4's GratefulDead.unity, RoboSceneController (ScheduledShowSceneController) has
    // m_cutSceneToPlay = null, causing Start() to immediately disable itself instead of playing the
    // baked Slate Cutscene ("11 - Box Of Rain (2015 Remastered Version)"). Auto-find Slate.Cutscene when null.
    var schedShowType = module.Types.FirstOrDefault(t => t.Name == "ScheduledShowSceneController");
    var schedStart = schedShowType?.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
    var cutsceneField = schedShowType?.Fields.FirstOrDefault(f => f.Name == "m_cutSceneToPlay");
    var cutsceneType = module.Types.FirstOrDefault(t => t.FullName == "Slate.Cutscene");

    if (schedShowType is not null && schedStart is not null && cutsceneField is not null && cutsceneType is not null)
    {
        // Locate UnityEngine.Object::op_Equality and UnityEngine.Object::FindObjectOfType<T>()
        MethodReference? objOpEq = null;
        MethodReference? findObjGenericDef = null;

        foreach (var mr in module.GetMemberReferences().OfType<MethodReference>())
        {
            if (mr.DeclaringType.FullName == "UnityEngine.Object")
            {
                if (mr.Name == "op_Equality" && mr.Parameters.Count == 2)
                    objOpEq ??= mr;
                else if (mr.Name == "FindObjectOfType" && mr.HasGenericParameters && mr.Parameters.Count == 0)
                    findObjGenericDef ??= mr;
            }
        }

        if (findObjGenericDef is null)
        {
            // Check generic instances already referenced in the module (e.g. FindObjectOfType<PlayerSpawnerController>)
            foreach (var t in module.Types)
            {
                foreach (var m in t.Methods.Where(m => m.HasBody))
                {
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.Operand is GenericInstanceMethod gim &&
                            gim.ElementMethod.Name == "FindObjectOfType" &&
                            gim.ElementMethod.DeclaringType.FullName == "UnityEngine.Object" &&
                            gim.ElementMethod.Parameters.Count == 0)
                        {
                            findObjGenericDef = gim.ElementMethod;
                            break;
                        }
                    }
                    if (findObjGenericDef is not null) break;
                }
                if (findObjGenericDef is not null) break;
            }
        }

        if (objOpEq is not null && findObjGenericDef is not null)
        {
            var findCutscene = new GenericInstanceMethod(findObjGenericDef);
            findCutscene.GenericArguments.Add(cutsceneType);

            var sil = schedStart.Body.GetILProcessor();
            var origFirst = schedStart.Body.Instructions[0];
            var patchIns = new[]
            {
                sil.Create(OpCodes.Ldarg_0),
                sil.Create(OpCodes.Ldfld, cutsceneField),
                sil.Create(OpCodes.Ldnull),
                sil.Create(OpCodes.Call, objOpEq),
                sil.Create(OpCodes.Brfalse, origFirst),
                sil.Create(OpCodes.Ldarg_0),
                sil.Create(OpCodes.Call, findCutscene),
                sil.Create(OpCodes.Stfld, cutsceneField)
            };
            foreach (var p in patchIns)
                sil.InsertBefore(origFirst, p);

            Console.WriteLine("  [Patch 6] Added ScheduledShowSceneController.Start() fallback to FindObjectOfType<Slate.Cutscene>() when m_cutSceneToPlay is null.");
        }
        else
        {
            Console.WriteLine($"  [Patch 6] Skipped (missing UnityEngine.Object refs: op_Equality={objOpEq != null}, FindObjectOfType={findObjGenericDef != null}).");
        }
    }

    // --- PATCH 7: Toggleable Solo Trips (single-player Trip activation via server.json "SoloTrips") ---
    // Allows a single player to activate 2-player Trips solo by holding the Trip + pulling trigger in one hand,
    // then touching/highlighting it with their other hand and pulling the other trigger. Controlled dynamically
    // by the server's GetUserTags response ("SoloTrips" tag), so setting "SoloTrips": false in server.json
    // restores 100% stock 2-player LAN Trip behavior with no re-patching required.
    var headAnchoredType = module.Types.FirstOrDefault(t => t.Name == "HeadAnchoredItemInteractive");
    var heldInteractiveType = module.Types.FirstOrDefault(t => t.Name == "HeldInteractive");
    var consumableItemInfoType = module.Types.FirstOrDefault(t => t.Name == "ConsumableItemInfo");
    var handContextType = module.Types.FirstOrDefault(t => t.Name == "HandContext");
    var featureMgrType = module.Types.FirstOrDefault(t => t.Name == "FeatureManager");

    if (headAnchoredType is not null && heldInteractiveType is not null && consumableItemInfoType is not null &&
        apc is not null && handContextType is not null && featureMgrType is not null)
    {
        var detectFeelers = headAnchoredType.Methods.FirstOrDefault(m => m.Name == "DetectNearbyFeelers" && m.HasBody);
        var useHeldItem = headAnchoredType.Methods.FirstOrDefault(m => m.Name == "UseHeldItem" && m.HasBody);
        var otherFeelerField = headAnchoredType.Fields.FirstOrDefault(f => f.Name == "m_otherPlayerFeeler");
        var otherPlayerField = headAnchoredType.Fields.FirstOrDefault(f => f.Name == "m_otherPlayerToTripWith");

        var getItemInfo = heldInteractiveType.Methods.FirstOrDefault(m => m.Name == "get_ItemInfo");
        var getParentPlayer = heldInteractiveType.Methods.FirstOrDefault(m => m.Name == "get_ParentPlayer");
        var getParentFeeler = heldInteractiveType.Methods.FirstOrDefault(m => m.Name == "get_ParentFeeler");

        var getIsLocalOwner = apc.Methods.FirstOrDefault(m => m.Name == "get_IsLocalPlayerOwner");
        var getIsViewingMenu = apc.Methods.FirstOrDefault(m => m.Name == "get_IsViewingPersonalMenu");
        var getHands = apc.Methods.FirstOrDefault(m => m.Name == "get_Hands");
        var handFeelerField = handContextType.Fields.FirstOrDefault(f => f.Name == "Feeler");

        var setEnabledStr = featureMgrType.Methods.FirstOrDefault(m =>
            m.Name == "SetEnabled" && m.HasBody && m.Parameters.Count == 2 &&
            m.Parameters[0].ParameterType.FullName == "System.String" &&
            m.Parameters[1].ParameterType.FullName == "System.Boolean");

        // Locate UnityEngine.Object::op_Equality / op_Inequality, Component::get_transform, Transform::get_position
        MethodReference? objOpEq = null;
        MethodReference? objOpIneq = null;
        MethodReference? compGetTransform = null;
        MethodReference? transGetPosition = null;
        foreach (var mr in module.GetMemberReferences().OfType<MethodReference>())
        {
            if (mr.DeclaringType.FullName == "UnityEngine.Object")
            {
                if (mr.Name == "op_Equality" && mr.Parameters.Count == 2) objOpEq ??= mr;
                else if (mr.Name == "op_Inequality" && mr.Parameters.Count == 2) objOpIneq ??= mr;
            }
            else if (mr.DeclaringType.FullName == "UnityEngine.Component" && mr.Name == "get_transform" && mr.Parameters.Count == 0)
            {
                compGetTransform ??= mr;
            }
            else if (mr.DeclaringType.FullName == "UnityEngine.Transform" && mr.Name == "get_position" && mr.Parameters.Count == 0)
            {
                transGetPosition ??= mr;
            }
        }

        MethodReference? vec3Distance = null;
        if (transGetPosition is not null)
        {
            var vec3Def = transGetPosition.ReturnType.Resolve();
            var distDef = vec3Def?.Methods.FirstOrDefault(m => m.Name == "Distance" && m.Parameters.Count == 2);
            if (distDef is not null)
                vec3Distance = module.ImportReference(distDef);
        }

        var strDef = module.TypeSystem.String.Resolve();
        var strOpEqDef = strDef?.Methods.FirstOrDefault(m => m.Name == "op_Equality" && m.Parameters.Count == 2);
        MethodReference? strOpEq = strOpEqDef is not null ? module.ImportReference(strOpEqDef) : null;

        if (detectFeelers is not null && useHeldItem is not null && otherFeelerField is not null && otherPlayerField is not null &&
            getItemInfo is not null && getParentPlayer is not null && getParentFeeler is not null &&
            getIsLocalOwner is not null && getIsViewingMenu is not null && getHands is not null && handFeelerField is not null &&
            setEnabledStr is not null && objOpEq is not null && objOpIneq is not null &&
            compGetTransform is not null && transGetPosition is not null && vec3Distance is not null && strOpEq is not null)
        {
            // 7a. Add public static bool HeadAnchoredItemInteractive.SoloTripsEnabled
            var soloTripsField = new FieldDefinition(
                "SoloTripsEnabled",
                FieldAttributes.Public | FieldAttributes.Static,
                module.TypeSystem.Boolean);
            headAnchoredType.Fields.Add(soloTripsField);

            // 7b. Hook FeatureManager.SetEnabled(string, bool) to intercept "SoloTrips" tag from server
            {
                var fil = setEnabledStr.Body.GetILProcessor();
                var origFirst = setEnabledStr.Body.Instructions[0];
                var hook = new[]
                {
                    fil.Create(OpCodes.Ldarg_1),
                    fil.Create(OpCodes.Ldstr, "SoloTrips"),
                    fil.Create(OpCodes.Call, strOpEq),
                    fil.Create(OpCodes.Brfalse, origFirst),
                    fil.Create(OpCodes.Ldarg_2),
                    fil.Create(OpCodes.Stsfld, soloTripsField),
                    fil.Create(OpCodes.Ret)
                };
                foreach (var ins in hook)
                    fil.InsertBefore(origFirst, ins);

                foreach (var ins in setEnabledStr.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
                    else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
                    else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
                    else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
                    else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
                    else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
                }
            }

            // 7c. Add HeadAnchoredItemInteractive.TryDetectLocalOtherHandFeeler() and call before final Ret of DetectNearbyFeelers()
            var tryLocalHelper = new MethodDefinition(
                "TryDetectLocalOtherHandFeeler",
                MethodAttributes.Private | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            tryLocalHelper.Body.InitLocals = true;

            var locParent = new VariableDefinition(apc);                                  // V_0
            var locHands = new VariableDefinition(getHands.ReturnType);                   // V_1 (HandContext[])
            var locPos = new VariableDefinition(transGetPosition.ReturnType);             // V_2 (Vector3)
            var locIdx = new VariableDefinition(module.TypeSystem.Int32);                 // V_3
            var locFeeler = new VariableDefinition(handFeelerField.FieldType);            // V_4 (VRFeeler)
            tryLocalHelper.Body.Variables.Add(locParent);
            tryLocalHelper.Body.Variables.Add(locHands);
            tryLocalHelper.Body.Variables.Add(locPos);
            tryLocalHelper.Body.Variables.Add(locIdx);
            tryLocalHelper.Body.Variables.Add(locFeeler);

            var til = tryLocalHelper.Body.GetILProcessor();
            var lblRet = til.Create(OpCodes.Ret);
            var lblLoopBody = til.Create(OpCodes.Ldloc, locHands);
            var lblLoopNext = til.Create(OpCodes.Ldloc, locIdx);
            var lblLoopCond = til.Create(OpCodes.Ldloc, locIdx);

            // if (!SoloTripsEnabled) return;
            til.Append(til.Create(OpCodes.Ldsfld, soloTripsField));
            til.Append(til.Create(OpCodes.Brfalse, lblRet));

            // if (m_otherPlayerFeeler != null) return;
            til.Append(til.Create(OpCodes.Ldarg_0));
            til.Append(til.Create(OpCodes.Ldfld, otherFeelerField));
            til.Append(til.Create(OpCodes.Ldnull));
            til.Append(til.Create(OpCodes.Call, objOpIneq));
            til.Append(til.Create(OpCodes.Brtrue, lblRet));

            // if (!(ItemInfo is ConsumableItemInfo)) return; (keeps AddFriend SharableItemInfo 2-player only)
            til.Append(til.Create(OpCodes.Ldarg_0));
            til.Append(til.Create(OpCodes.Call, getItemInfo));
            til.Append(til.Create(OpCodes.Isinst, consumableItemInfoType));
            til.Append(til.Create(OpCodes.Brfalse, lblRet));

            // AbstractPlayerController parent = ParentPlayer;
            // if (parent == null || !parent.IsLocalPlayerOwner || parent.IsViewingPersonalMenu) return;
            til.Append(til.Create(OpCodes.Ldarg_0));
            til.Append(til.Create(OpCodes.Call, getParentPlayer));
            til.Append(til.Create(OpCodes.Stloc, locParent));

            til.Append(til.Create(OpCodes.Ldloc, locParent));
            til.Append(til.Create(OpCodes.Ldnull));
            til.Append(til.Create(OpCodes.Call, objOpEq));
            til.Append(til.Create(OpCodes.Brtrue, lblRet));

            til.Append(til.Create(OpCodes.Ldloc, locParent));
            til.Append(til.Create(OpCodes.Callvirt, getIsLocalOwner));
            til.Append(til.Create(OpCodes.Brfalse, lblRet));

            til.Append(til.Create(OpCodes.Ldloc, locParent));
            til.Append(til.Create(OpCodes.Callvirt, getIsViewingMenu));
            til.Append(til.Create(OpCodes.Brtrue, lblRet));

            // HandContext[] hands = parent.Hands; if (hands == null) return;
            til.Append(til.Create(OpCodes.Ldloc, locParent));
            til.Append(til.Create(OpCodes.Callvirt, getHands));
            til.Append(til.Create(OpCodes.Stloc, locHands));
            til.Append(til.Create(OpCodes.Ldloc, locHands));
            til.Append(til.Create(OpCodes.Brfalse, lblRet));

            // Vector3 pos = transform.position;
            til.Append(til.Create(OpCodes.Ldarg_0));
            til.Append(til.Create(OpCodes.Call, compGetTransform));
            til.Append(til.Create(OpCodes.Callvirt, transGetPosition));
            til.Append(til.Create(OpCodes.Stloc, locPos));

            // for (int i = 0; i < hands.Length; i++)
            til.Append(til.Create(OpCodes.Ldc_I4_0));
            til.Append(til.Create(OpCodes.Stloc, locIdx));
            til.Append(til.Create(OpCodes.Br, lblLoopCond));

            // VRFeeler feeler = hands[i].Feeler;
            til.Append(lblLoopBody);
            til.Append(til.Create(OpCodes.Ldloc, locIdx));
            til.Append(til.Create(OpCodes.Ldelema, handContextType));
            til.Append(til.Create(OpCodes.Ldfld, handFeelerField));
            til.Append(til.Create(OpCodes.Stloc, locFeeler));

            // if (feeler != null && feeler != ParentFeeler && Vector3.Distance(feeler.transform.position, pos) < 0.25f)
            til.Append(til.Create(OpCodes.Ldloc, locFeeler));
            til.Append(til.Create(OpCodes.Ldnull));
            til.Append(til.Create(OpCodes.Call, objOpIneq));
            til.Append(til.Create(OpCodes.Brfalse, lblLoopNext));

            til.Append(til.Create(OpCodes.Ldloc, locFeeler));
            til.Append(til.Create(OpCodes.Ldarg_0));
            til.Append(til.Create(OpCodes.Call, getParentFeeler));
            til.Append(til.Create(OpCodes.Call, objOpIneq));
            til.Append(til.Create(OpCodes.Brfalse, lblLoopNext));

            til.Append(til.Create(OpCodes.Ldloc, locFeeler));
            til.Append(til.Create(OpCodes.Callvirt, compGetTransform));
            til.Append(til.Create(OpCodes.Callvirt, transGetPosition));
            til.Append(til.Create(OpCodes.Ldloc, locPos));
            til.Append(til.Create(OpCodes.Call, vec3Distance));
            til.Append(til.Create(OpCodes.Ldc_R4, 0.25f));
            til.Append(til.Create(OpCodes.Bge_Un, lblLoopNext));

            // m_otherPlayerFeeler = feeler; return;
            til.Append(til.Create(OpCodes.Ldarg_0));
            til.Append(til.Create(OpCodes.Ldloc, locFeeler));
            til.Append(til.Create(OpCodes.Stfld, otherFeelerField));
            til.Append(til.Create(OpCodes.Ret));

            // i++
            til.Append(lblLoopNext);
            til.Append(til.Create(OpCodes.Ldc_I4_1));
            til.Append(til.Create(OpCodes.Add));
            til.Append(til.Create(OpCodes.Stloc, locIdx));

            // i < hands.Length
            til.Append(lblLoopCond);
            til.Append(til.Create(OpCodes.Ldloc, locHands));
            til.Append(til.Create(OpCodes.Ldlen));
            til.Append(til.Create(OpCodes.Conv_I4));
            til.Append(til.Create(OpCodes.Blt, lblLoopBody));
            til.Append(lblRet);

            headAnchoredType.Methods.Add(tryLocalHelper);

            // Call TryDetectLocalOtherHandFeeler() right before the final Ret of DetectNearbyFeelers()
            var dil = detectFeelers.Body.GetILProcessor();
            var finalRet = detectFeelers.Body.Instructions[detectFeelers.Body.Instructions.Count - 1];
            var callLdArg0 = dil.Create(OpCodes.Ldarg_0);
            var callTryLocal = dil.Create(OpCodes.Call, tryLocalHelper);
            dil.InsertBefore(finalRet, callLdArg0);
            dil.InsertBefore(finalRet, callTryLocal);
            foreach (var ins in detectFeelers.Body.Instructions)
            {
                if (ins.Operand == finalRet)
                    ins.Operand = callLdArg0;
                if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
                else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
                else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
                else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
                else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
                else if (ins.OpCode == OpCodes.Bge_S) ins.OpCode = OpCodes.Bge;
                else if (ins.OpCode == OpCodes.Bge_Un_S) ins.OpCode = OpCodes.Bge_Un;
                else if (ins.OpCode == OpCodes.Blt_S) ins.OpCode = OpCodes.Blt;
                else if (ins.OpCode == OpCodes.Blt_Un_S) ins.OpCode = OpCodes.Blt_Un;
                else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
            }

            // 7d. Guard duplicate RPCSend_ShareItemWithEveryoneExceptSender in UseHeldItem() when m_otherPlayerToTripWith == ParentPlayer
            var uInstrs = useHeldItem.Body.Instructions;
            int firstRetIdx = -1;
            for (int i = 0; i < uInstrs.Count; i++)
            {
                if (uInstrs[i].OpCode == OpCodes.Ret)
                {
                    firstRetIdx = i;
                    break;
                }
            }
            var rpcCallIndices = new List<int>();
            for (int i = Math.Max(0, firstRetIdx + 1); i < uInstrs.Count; i++)
            {
                if (uInstrs[i].Operand is MethodReference mr && mr.Name == "RPCSend_ShareItemWithEveryoneExceptSender")
                    rpcCallIndices.Add(i);
            }

            if (firstRetIdx >= 0 && rpcCallIndices.Count >= 2)
            {
                var firstRpcStart = uInstrs[firstRetIdx + 1];
                var secondRpcStart = uInstrs[rpcCallIndices[0] + 1];
                var uil = useHeldItem.Body.GetILProcessor();
                var guardStart = uil.Create(OpCodes.Ldarg_0);
                var guardIns = new[]
                {
                    guardStart,
                    uil.Create(OpCodes.Ldfld, otherPlayerField),
                    uil.Create(OpCodes.Ldarg_0),
                    uil.Create(OpCodes.Call, getParentPlayer),
                    uil.Create(OpCodes.Call, objOpEq),
                    uil.Create(OpCodes.Brtrue, secondRpcStart)
                };
                foreach (var g in guardIns)
                    uil.InsertBefore(firstRpcStart, g);

                foreach (var ins in useHeldItem.Body.Instructions)
                {
                    if (ins.Operand == firstRpcStart)
                        ins.Operand = guardStart;
                    if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
                    else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
                    else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
                    else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
                    else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
                    else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
                }

                Console.WriteLine("  [Patch 7] Enabled toggleable Solo Trips (FeatureManager 'SoloTrips' tag + local other-hand detection + deduped share RPC).");
            }
            else
            {
                Console.WriteLine($"  [Patch 7] WARNING: UseHeldItem RPC pattern did not match (firstRet={firstRetIdx}, rpcCalls={rpcCallIndices.Count}).");
            }
        }
        else
        {
            Console.WriteLine("  [Patch 7] Skipped (missing required HeadAnchoredItemInteractive/FeatureManager refs).");
        }
    }

    // --- PATCH 8: Allow NetworkManager.config (and other *.config files) to load all fields in retail 2019/2020 builds ---
    // In Wave 0.23+ retail builds (BuildInformation.DevBuild == false), GameSystemWithPersistentSettings<T>.LoadUserEditableConfigFile
    // skips every JSON field not marked [UserEditableField], causing NetworkManager.config's OverrideServerSettings,
    // ServerAddress, and ServerPort to be silently ignored on fresh Steam installs (falling back to dead ButterService).
    // Replacing `bool readSource = BuildInformation.DevBuild;` with `bool readSource = true;` restores full config loading.
    var gspsType = module.Types.FirstOrDefault(t => t.Name == "GameSystemWithPersistentSettings`1");
    var loadUserEditable = gspsType?.Methods.FirstOrDefault(m => m.Name == "LoadUserEditableConfigFile" && m.HasBody);
    if (loadUserEditable is not null)
    {
        var lInstrs = loadUserEditable.Body.Instructions;
        bool patchedConfigLoader = false;
        for (int i = 0; i < lInstrs.Count - 1; i++)
        {
            if (lInstrs[i].OpCode == OpCodes.Call &&
                lInstrs[i].Operand is MethodReference mr &&
                mr.Name == "get_DevBuild" &&
                lInstrs[i + 1].OpCode == OpCodes.Stfld &&
                lInstrs[i + 1].Operand is FieldReference fr &&
                fr.Name == "readSource")
            {
                lInstrs[i].OpCode = OpCodes.Ldc_I4_1;
                lInstrs[i].Operand = null;
                patchedConfigLoader = true;
                break;
            }
        }
        if (patchedConfigLoader)
            Console.WriteLine("  [Patch 8] Enabled full *.config loading in GameSystemWithPersistentSettings.LoadUserEditableConfigFile (fixes NetworkManager.config on fresh retail Steam installs).");
        else
            Console.WriteLine("  [Patch 8] Skipped (LoadUserEditableConfigFile pattern did not match).");
    }

    asm.Write(dllPath);
    Console.WriteLine($"  Wrote patched assembly: {dllPath}");
}

return 0;
