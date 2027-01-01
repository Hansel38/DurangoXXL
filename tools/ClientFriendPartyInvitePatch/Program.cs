using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class Program
{
    private const string FriendListPageName = "Durango.UI.FriendListPage";
    private const string PlayerInfoWidgetName = "Durango.UI.PlayerInfoWidget";
    private const string PlayerInfoPopupName = "Durango.UI.Popup.PlayerInfoPopup";
    private const string PartySystemName = "Durango.Logic.PartySystem";

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2 || (args[0] != "patch" && args[0] != "verify"))
            {
                Console.Error.WriteLine("Usage: ClientFriendPartyInvitePatch <patch|verify> <Assembly-CSharp.dll>");
                return 2;
            }

            string mode = args[0];
            string assemblyPath = Path.GetFullPath(args[1]);
            if (!File.Exists(assemblyPath))
                throw new FileNotFoundException("Assembly-CSharp.dll was not found.", assemblyPath);

            if (mode == "verify")
            {
                using AssemblyDefinition assembly = ReadAssembly(assemblyPath);
                VerifyPatched(assembly.MainModule);
                Console.WriteLine("PASS Friend List row opens the built-in player profile action path.");
                Console.WriteLine("PASS Player profile exposes the existing Party Invite action and handler.");
                return 0;
            }

            Patch(assemblyPath);
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("ERROR " + exception.Message);
            return 1;
        }
    }

    private static void Patch(string assemblyPath)
    {
        string originalHash = ComputeSha256(assemblyPath);
        string? temporaryPath = null;

        try
        {
            using (AssemblyDefinition assembly = ReadAssembly(assemblyPath))
            {
                ModuleDefinition module = assembly.MainModule;
                Contract contract = VerifyContract(module);
                if (HasProfileEnablePatch(contract.Setter, contract.ProfileFlag))
                {
                    VerifyPatched(module);
                    Console.WriteLine("Already patched; no file changes made.");
                    return;
                }

                if (assembly.Name.HasPublicKey)
                    throw new InvalidOperationException("The client assembly is strong-name signed; refusing to invalidate its signature.");

                MethodDefinition setter = contract.Setter;
                Instruction setCall = FindWidgetSetCall(setter);
                ILProcessor il = setter.Body.GetILProcessor();
                var loadWidget = Instruction.Create(OpCodes.Ldarg_1);
                var loadTrue = Instruction.Create(OpCodes.Ldc_I4_1);
                var storeFlag = Instruction.Create(OpCodes.Stfld, contract.ProfileFlag);

                il.InsertAfter(setCall, loadWidget);
                il.InsertAfter(loadWidget, loadTrue);
                il.InsertAfter(loadTrue, storeFlag);

                temporaryPath = Path.Combine(
                    Path.GetDirectoryName(assemblyPath)!,
                    $".{Path.GetFileName(assemblyPath)}.{Guid.NewGuid():N}.tmp");
                assembly.Write(temporaryPath);
            }

            using (AssemblyDefinition patched = ReadAssembly(temporaryPath))
                VerifyPatched(patched.MainModule);

            if (!string.Equals(ComputeSha256(assemblyPath), originalHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The client DLL changed while the patch was being prepared; refusing to overwrite it.");

            string backupPath = CreateVerifiedBackup(assemblyPath, originalHash);
            File.Move(temporaryPath, assemblyPath, overwrite: true);
            temporaryPath = null;

            Console.WriteLine("PASS Friend List rows now open the existing player profile popup.");
            Console.WriteLine("PASS The popup already contains the Party Invite button and handler.");
            Console.WriteLine("Backup: " + backupPath);
            Console.WriteLine("Patched: " + assemblyPath);
        }
        finally
        {
            if (temporaryPath is not null && File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static AssemblyDefinition ReadAssembly(string path)
    {
        // Unity's Assembly-CSharp references modules next to the DLL (for example
        // UnityEngine.CoreModule.dll). Resolve from that Managed folder instead of
        // relying on the CI runner's global assembly search paths.
        var resolver = new DefaultAssemblyResolver();
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new InvalidOperationException("Could not locate the client Managed directory.");
        resolver.AddSearchDirectory(directory);

        return AssemblyDefinition.ReadAssembly(path, new ReaderParameters
        {
            AssemblyResolver = resolver,
            InMemory = true,
            ReadSymbols = false,
            ReadingMode = ReadingMode.Immediate
        });
    }

    private static Contract VerifyContract(ModuleDefinition module)
    {
        TypeDefinition friendListPage = RequireType(module, FriendListPageName);
        TypeDefinition playerInfoWidget = RequireType(module, PlayerInfoWidgetName);
        TypeDefinition playerInfoPopup = RequireType(module, PlayerInfoPopupName);
        RequireType(module, PartySystemName);

        MethodDefinition setter = RequireMethod(friendListPage, "PlayerInfoSetter");
        if (setter.IsStatic || setter.ReturnType.MetadataType != MetadataType.Void ||
            setter.Parameters.Count != 2 ||
            setter.Parameters[0].ParameterType.FullName != PlayerInfoWidgetName ||
            setter.Parameters[1].ParameterType.FullName != "System.String")
        {
            throw new InvalidOperationException("FriendListPage.PlayerInfoSetter has an unexpected signature; no changes were made.");
        }

        FieldDefinition profileFlag = playerInfoWidget.Fields.SingleOrDefault(field => field.Name == "_showProfileToolTip")
            ?? throw new InvalidOperationException("PlayerInfoWidget._showProfileToolTip was not found.");
        if (profileFlag.IsStatic || profileFlag.FieldType.MetadataType != MetadataType.Boolean)
            throw new InvalidOperationException("PlayerInfoWidget._showProfileToolTip has an unexpected field type.");

        MethodDefinition onClick = RequireMethod(playerInfoWidget, "OnClick");
        MethodDefinition showProfile = RequireMethod(playerInfoWidget, "ShowProfileTooltip");
        if (!ReferencesField(onClick, profileFlag) || !Calls(onClick, PlayerInfoWidgetName, "ShowProfileTooltip"))
            throw new InvalidOperationException("PlayerInfoWidget.OnClick no longer uses the profile-tooltip flag.");

        if (!Calls(showProfile, PlayerInfoPopupName, "RequestShow"))
            throw new InvalidOperationException("PlayerInfoWidget.ShowProfileTooltip no longer opens PlayerInfoPopup.");

        MethodDefinition fillLowerPane = RequireMethod(playerInfoPopup, "FillLowerPane");
        MethodDefinition clickHandler = RequireMethod(playerInfoPopup, "DoButtonClick");
        if (!Calls(fillLowerPane, PartySystemName, "CanInvite") || !AddsButtonType(fillLowerPane, 9))
            throw new InvalidOperationException("PlayerInfoPopup no longer adds its Party Invite button under the expected condition.");
        if (!Calls(clickHandler, PartySystemName, "InviteIntoParty"))
            throw new InvalidOperationException("PlayerInfoPopup no longer routes its Party Invite button to PartySystem.InviteIntoParty.");

        _ = FindWidgetSetCall(setter);
        return new Contract(setter, profileFlag);
    }

    private static void VerifyPatched(ModuleDefinition module)
    {
        Contract contract = VerifyContract(module);
        if (!HasProfileEnablePatch(contract.Setter, contract.ProfileFlag))
            throw new InvalidOperationException("The Friend List profile activation patch is not present.");
    }

    private static bool HasProfileEnablePatch(MethodDefinition setter, FieldDefinition profileFlag)
    {
        IList<Instruction> instructions = setter.Body.Instructions;
        for (int i = 0; i <= instructions.Count - 3; i++)
        {
            if (instructions[i].OpCode.Code == Code.Ldarg_1 &&
                instructions[i + 1].OpCode.Code == Code.Ldc_I4_1 &&
                instructions[i + 2].OpCode.Code == Code.Stfld &&
                instructions[i + 2].Operand is FieldReference field &&
                field.FullName == profileFlag.FullName)
                return true;
        }
        return false;
    }

    private static Instruction FindWidgetSetCall(MethodDefinition setter)
    {
        Instruction[] matches = setter.Body.Instructions
            .Where(instruction => instruction.OpCode.Code == Code.Callvirt &&
                instruction.Operand is MethodReference method &&
                method.Name == "Set" && method.DeclaringType.FullName == PlayerInfoWidgetName)
            .ToArray();

        if (matches.Length != 1)
            throw new InvalidOperationException("FriendListPage.PlayerInfoSetter does not contain exactly one PlayerInfoWidget.Set call.");

        Instruction call = matches[0];
        IList<Instruction> instructions = setter.Body.Instructions;
        int index = instructions.IndexOf(call);
        if (index < 3 || instructions[index - 3].OpCode.Code != Code.Ldarg_1 ||
            instructions[index - 2].OpCode.Code != Code.Ldarg_2 ||
            instructions[index - 1].OpCode.Code != Code.Ldc_I4_M1)
        {
            throw new InvalidOperationException("FriendListPage.PlayerInfoSetter no longer has the expected widget/entity initialization sequence.");
        }
        return call;
    }

    private static bool AddsButtonType(MethodDefinition method, int buttonType)
    {
        IList<Instruction> instructions = method.Body.Instructions;
        for (int i = 0; i < instructions.Count - 1; i++)
        {
            if (IsInteger(instructions[i], buttonType) &&
                instructions[i + 1].Operand is MethodReference called &&
                called.Name == "AddButton" && called.DeclaringType.FullName == PlayerInfoPopupName)
                return true;
        }
        return false;
    }

    private static bool IsInteger(Instruction instruction, int expected) => instruction.OpCode.Code switch
    {
        Code.Ldc_I4_M1 => expected == -1,
        Code.Ldc_I4_0 => expected == 0,
        Code.Ldc_I4_1 => expected == 1,
        Code.Ldc_I4_2 => expected == 2,
        Code.Ldc_I4_3 => expected == 3,
        Code.Ldc_I4_4 => expected == 4,
        Code.Ldc_I4_5 => expected == 5,
        Code.Ldc_I4_6 => expected == 6,
        Code.Ldc_I4_7 => expected == 7,
        Code.Ldc_I4_8 => expected == 8,
        Code.Ldc_I4_S => instruction.Operand is sbyte shortValue && shortValue == expected,
        Code.Ldc_I4 => instruction.Operand is int integerValue && integerValue == expected,
        _ => false
    };

    private static bool ReferencesField(MethodDefinition method, FieldDefinition expected) =>
        method.Body.Instructions.Any(instruction =>
            instruction.OpCode.Code == Code.Ldfld &&
            instruction.Operand is FieldReference field &&
            field.FullName == expected.FullName);

    private static bool Calls(MethodDefinition method, string declaringType, string methodName) =>
        method.Body.Instructions.Any(instruction =>
            instruction.Operand is MethodReference called &&
            called.Name == methodName && called.DeclaringType.FullName == declaringType);

    private static TypeDefinition RequireType(ModuleDefinition module, string fullName) =>
        module.Types.SelectMany(FlattenTypes).SingleOrDefault(type => type.FullName == fullName)
        ?? throw new InvalidOperationException($"Required client type '{fullName}' was not found.");

    private static IEnumerable<TypeDefinition> FlattenTypes(TypeDefinition type)
    {
        yield return type;
        foreach (TypeDefinition nested in type.NestedTypes)
        foreach (TypeDefinition child in FlattenTypes(nested))
            yield return child;
    }

    private static MethodDefinition RequireMethod(TypeDefinition type, string name) =>
        type.Methods.SingleOrDefault(method => method.Name == name)
        ?? throw new InvalidOperationException($"Required method '{type.FullName}::{name}' was not found or was ambiguous.");

    private static string CreateVerifiedBackup(string assemblyPath, string expectedHash)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            throw new InvalidOperationException("Could not locate the local application-data directory for a safe backup.");

        string backupDirectory = Path.Combine(localAppData, "DurangoXXL", "client-backups");
        Directory.CreateDirectory(backupDirectory);
        string backupPath = Path.Combine(backupDirectory, $"Assembly-CSharp.{expectedHash[..12]}.original.dll");

        if (!File.Exists(backupPath))
            File.Copy(assemblyPath, backupPath, overwrite: false);

        if (!string.Equals(ComputeSha256(backupPath), expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The existing client backup does not match the original DLL; refusing to patch.");

        return backupPath;
    }

    private static string ComputeSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed record Contract(MethodDefinition Setter, FieldDefinition ProfileFlag);
}
