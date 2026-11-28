using System.Buffers.Binary;
using System.Runtime.InteropServices;
using SPTushonka.NativeCompatibility;
using Iced.Intel;

internal static class Program
{
    private const string Fixture = "owned_export_alias_fixture.dll";
    private const uint PageReadWrite = 0x04;
    private const uint PageReadOnly = 0x02;
    private const uint PageExecuteRead = 0x20;
    private const uint MemFree = 0x10000;
    private static int passed;

    private static unsafe void Main()
    {
        nint module = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, Fixture));
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Program).Assembly,
                (name, _, _) => name == Fixture ? module : 0);

            nint originalAdd = NativeLibrary.GetExport(module, "original_add");
            nint originalData = NativeLibrary.GetExport(module, "original_data");
            nint hiddenAdd = GetProcAddressByOrdinal(module, 10);
            nint originalMultiply = NativeLibrary.GetExport(module, "z_original_multiply");
            Check("baseline original names, data, ordinals, sparse ordinal and ordinal-only function",
                Call(originalAdd, 5) == 7 && Marshal.ReadInt32(originalData) == 37 &&
                GetProcAddressByOrdinal(module, 7) == originalAdd &&
                GetProcAddressByOrdinal(module, 8) == originalData &&
                GetProcAddressByOrdinal(module, 11) == originalMultiply &&
                Call(hiddenAdd, 5) == 13 && !NativeLibrary.TryGetExport(module, "hidden_add", out _) &&
                !NativeLibrary.TryGetExport(module, "A_add", out _));

            nint slot = DirectorySlot(module);
            long originalDirectory = Marshal.ReadInt64(slot);
            uint originalHeaderProtection = RegionAt(slot).Protect;
            uint* priorDirectory = (uint*)(module + DirectoryRva(originalDirectory));
            uint* priorFunctions = (uint*)(module + priorDirectory[7]);
            byte[] originalCode = new ReadOnlySpan<byte>((void*)originalAdd, 16).ToArray();
            var priorBytes = new ReadOnlySpan<byte>(priorDirectory, checked((int)DirectorySize(originalDirectory)));
            byte[] originalExportBytes = priorBytes.ToArray();
            Check("baseline export address table has ordinal-9 gap", priorFunctions[2] == 0);

            var addition = new Dictionary<string, string> { ["A_add"] = "original_add" };
            ExpectThrows<ArgumentException>("reject alias collision", () =>
                ExportAliases.Install(module, new Dictionary<string, string> { ["original_add"] = "original_data" }));
            ExpectThrows<ArgumentException>("reject unknown source", () =>
                ExportAliases.Install(module, new Dictionary<string, string> { ["A_add"] = "absent" }));
            ExpectThrows<ArgumentException>("reject a non-ASCII name", () =>
                ExportAliases.Install(module, new Dictionary<string, string> { ["\u00c0_add"] = "original_add" }));
            ExpectThrows<ArgumentException>("reject an interior module address", () =>
                ExportAliases.Install(module + 1, addition));
            ExpectThrows<ArgumentException>("reject adapter key without exact alias",
                () => ExportAliases.Install(module, addition, new Dictionary<string, nint> { ["A_ADD"] = originalMultiply }));
            ExpectThrows<ArgumentException>("reject null adapter",
                () => ExportAliases.Install(module, addition, new Dictionary<string, nint> { ["A_add"] = 0 }));
            nint outOfRange = checked((nint)((ulong)module + uint.MaxValue + 1));
            ExpectThrows<ArgumentException>("reject adapter not representable as unsigned RVA",
                () => ExportAliases.Install(module, addition, new Dictionary<string, nint> { ["A_add"] = outOfRange }));
            ExpectThrows<ArgumentException>("reject non-executable adapter",
                () => ExportAliases.Install(module, addition, new Dictionary<string, nint> { ["A_add"] = originalData }));

            SetDirectory(slot, PackDirectory(uint.MaxValue - 15, 40));
            try
            {
                ExpectThrows<BadImageFormatException>("reject export data directory RVA overflow", () =>
                    ExportAliases.Install(module, addition));
            }
            finally
            {
                SetDirectory(slot, originalDirectory);
            }
            nint ordinalBase = (nint)(priorDirectory + 4);
            SetFixtureData(ordinalBase, 4, () => Marshal.WriteInt32(ordinalBase, ushort.MaxValue - 4));
            try
            {
                ExpectThrows<ArgumentException>("reject alias ordinal overflow", () =>
                    ExportAliases.Install(module, addition));
            }
            finally
            {
                SetFixtureData(ordinalBase, 4, () => Marshal.WriteInt32(ordinalBase, 7));
            }
            nint firstOrdinal = module + (nint)priorDirectory[9];
            short originalFirstOrdinal = Marshal.ReadInt16(firstOrdinal);
            SetFixtureData(firstOrdinal, 2, () => Marshal.WriteInt16(firstOrdinal, 123));
            try
            {
                ExpectThrows<BadImageFormatException>("reject out-of-bounds ordinal-table index", () =>
                    ExportAliases.Install(module, addition));
            }
            finally
            {
                SetFixtureData(firstOrdinal, 2, () => Marshal.WriteInt16(firstOrdinal, originalFirstOrdinal));
            }
            Check("rejected installs keep the header and its protection",
                Marshal.ReadInt64(slot) == originalDirectory && RegionAt(slot).Protect == originalHeaderProtection);

            var aliases = new Dictionary<string, string>
            {
                ["zz_alias"] = "z_original_multiply",
                ["original_amend"] = "original_add",
                ["A_add"] = "original_add",
                ["B_adapted"] = "original_add",
                ["Z_data"] = "original_data"
            };

            nint allocation;
            using (ExportAliases installed = ExportAliases.Install(module, aliases,
                new Dictionary<string, nint> { ["B_adapted"] = originalMultiply }))
            {
                long newDirectoryPair = Marshal.ReadInt64(slot);
                uint newDirectoryRva = DirectoryRva(newDirectoryPair);
                allocation = module + (nint)newDirectoryRva;
                uint* newDirectory = (uint*)allocation;
                uint* newFunctions = (uint*)(module + newDirectory[7]);
                ushort aIndex = checked((ushort)(installed.AliasOrdinals["A_add"] - newDirectory[4]));
                ushort amendIndex = checked((ushort)(installed.AliasOrdinals["original_amend"] - newDirectory[4]));
                Check("new export directory is separate read-only memory within unsigned RVA range",
                    newDirectoryPair != originalDirectory && RegionAt(allocation).Protect == PageReadOnly &&
                    RegionAt(slot).Protect == originalHeaderProtection &&
                    (ulong)newDirectoryRva + DirectorySize(newDirectoryPair) <= uint.MaxValue);
                Check("aliases have fresh distinct slots and source function RVAs are preserved",
                    aIndex >= priorDirectory[5] && amendIndex >= priorDirectory[5] && aIndex != amendIndex &&
                    newFunctions[0] == priorFunctions[0] && newFunctions[1] == priorFunctions[1] &&
                    newFunctions[2] == 0 && newFunctions[3] == priorFunctions[3] && newFunctions[4] == priorFunctions[4] &&
                    newFunctions[aIndex] == priorFunctions[0] && newFunctions[amendIndex] == priorFunctions[0]);
                Check("NativeLibrary resolves aliases across the sorted name table",
                    NativeLibrary.GetExport(module, "A_add") == originalAdd &&
                    NativeLibrary.GetExport(module, "original_amend") == originalAdd &&
                    NativeLibrary.GetExport(module, "Z_data") == originalData &&
                    NativeLibrary.GetExport(module, "zz_alias") == originalMultiply &&
                    !NativeLibrary.TryGetExport(module, "a_add", out _));
                Check("GetProcAddress resolves aliased names and ordinals",
                    GetProcAddressByName(module, "A_add") == originalAdd &&
                    GetProcAddressByOrdinal(module, installed.AliasOrdinals["A_add"]) == originalAdd &&
                    GetProcAddressByOrdinal(module, installed.AliasOrdinals["original_amend"]) == originalAdd &&
                    GetProcAddressByOrdinal(module, installed.AliasOrdinals["Z_data"]) == originalData &&
                    GetProcAddressByOrdinal(module, installed.AliasOrdinals["zz_alias"]) == originalMultiply);
                Check("original names and ordinals still call the original code and data",
                    NativeLibrary.GetExport(module, "original_add") == originalAdd &&
                    NativeLibrary.GetExport(module, "original_data") == originalData &&
                    NativeLibrary.GetExport(module, "z_original_multiply") == originalMultiply &&
                    GetProcAddressByOrdinal(module, 7) == originalAdd &&
                    GetProcAddressByOrdinal(module, 8) == originalData &&
                    GetProcAddressByOrdinal(module, 10) == hiddenAdd &&
                    GetProcAddressByOrdinal(module, 11) == originalMultiply &&
                    Call(originalMultiply, 9) == 18 && Call(hiddenAdd, 9) == 17 &&
                    Marshal.ReadInt32(NativeLibrary.GetExport(module, "Z_data")) == 37);
                Check("first DllImport binding can invoke the added name", CanonicalAdd(40) == 42);
                Check("adapter alias uses another function with original still returning its own result",
                    NativeLibrary.GetExport(module, "B_adapted") == originalMultiply &&
                    GetProcAddressByOrdinal(module, installed.AliasOrdinals["B_adapted"]) == originalMultiply &&
                    CanonicalAdapted(40) == 80 && Call(originalAdd, 40) == 42);
                Check("original code and export directory bytes are untouched",
                    new ReadOnlySpan<byte>((void*)originalAdd, 16).SequenceEqual(originalCode) &&
                    priorBytes.SequenceEqual(originalExportBytes));

                ExpectThrows<InvalidOperationException>("reject a second installation", () =>
                    ExportAliases.Install(module, aliases));
                SetDirectory(slot, PackDirectory(newDirectoryRva, DirectorySize(newDirectoryPair) - 1));
                try
                {
                    ExpectThrows<InvalidOperationException>("refuse disposal after an external directory change",
                        installed.Dispose);
                    Check("changed directory still owns its allocation", RegionAt(allocation).Protect == PageReadOnly);
                }
                finally
                {
                    SetDirectory(slot, newDirectoryPair);
                }
            }

            Check("dispose restores old header protection and releases storage",
                Marshal.ReadInt64(slot) == originalDirectory &&
                RegionAt(slot).Protect == originalHeaderProtection && RegionAt(allocation).State == MemFree);
            Check("aliases no longer resolve after disposal and original callable addresses survive",
                !NativeLibrary.TryGetExport(module, "A_add", out _) && GetProcAddressByName(module, "zz_alias") == 0 &&
                GetProcAddressByOrdinal(module, 12) == 0 && GetProcAddressByOrdinal(module, 7) == originalAdd &&
                Call(NativeLibrary.GetExport(module, "original_add"), 8) == 10);

            using (ExportAliases reinstalled = ExportAliases.Install(module, aliases))
                Check("can reinstall after disposal", NativeLibrary.GetExport(module, "A_add") == originalAdd);

            TestForwarder();
            TestExternalTarget(module);
            TestModuleReference();
            TestNativeAdapters();
            Console.WriteLine($"PASS {passed} checks");
        }
        finally
        {
            NativeLibrary.Free(module);
        }
    }

    private static void TestForwarder()
    {
        nint module = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "owned_forwarder_fixture.dll"));
        try
        {
            nint forwarded = GetProcAddressByName(module, "forwarded_add");
            nint slot = DirectorySlot(module);
            long originalDirectory = Marshal.ReadInt64(slot);
            Check("owned fixture contains a working export forwarder", forwarded != 0 && Call(forwarded, 3) == 5);
            ExpectThrows<NotSupportedException>("reject a forwarded export table", () =>
                ExportAliases.Install(module, new Dictionary<string, string> { ["A_add"] = "forwarded_add" }));
            Check("rejected forwarder retains prior directory and forwarder binding",
                Marshal.ReadInt64(slot) == originalDirectory && GetProcAddressByName(module, "forwarded_add") == forwarded);
        }
        finally
        {
            NativeLibrary.Free(module);
        }
    }

    private static void TestModuleReference()
    {
        const string retainedFixture = "owned_retained_fixture.dll";
        nint external = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, retainedFixture));
        try
        {
            using ExportAliases installed = ExportAliases.Install(external,
                new Dictionary<string, string> { ["A_add"] = "original_add" });
            NativeLibrary.Free(external);
            external = 0;
            nint retained = GetModuleHandleW(retainedFixture);
            Check("installation owns a module reference independently of the caller",
                retained != 0 && Call(NativeLibrary.GetExport(retained, "A_add"), 14) == 16);
        }
        finally
        {
            if (external != 0)
                NativeLibrary.Free(external);
        }
        Check("disposal releases the retained module reference", GetModuleHandleW(retainedFixture) == 0);
    }

    private static void TestExternalTarget(nint module)
    {
        const string externalFixture = "owned_retained_fixture.dll";
        nint external = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, externalFixture));
        try
        {
            nint target = NativeLibrary.GetExport(external, "z_original_multiply");
            ulong offset = checked((ulong)target - (ulong)module);
            Check("external fixture function occupies an unsigned RVA beyond signed Int32",
                offset > int.MaxValue && offset <= uint.MaxValue);
            const string alias = "external_adapter";
            using (ExportAliases installed = ExportAliases.Install(module,
                new Dictionary<string, string> { [alias] = "original_add" },
                new Dictionary<string, nint> { [alias] = target }))
            {
                Check("Windows resolves a caller-owned adapter outside the original image",
                    NativeLibrary.GetExport(module, alias) == target &&
                    GetProcAddressByOrdinal(module, installed.AliasOrdinals[alias]) == target &&
                    Call(target, 6) == 12 &&
                    Call(NativeLibrary.GetExport(module, "original_add"), 6) == 8);
            }
            Check("disposal keeps caller-owned adapter mapped and callable",
                GetModuleHandleW(externalFixture) == external && Call(target, 7) == 14 &&
                !NativeLibrary.TryGetExport(module, alias, out _));
        }
        finally
        {
            NativeLibrary.Free(external);
        }
    }

    private static void TestNativeAdapters()
    {
        nint module = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "owned_adapter_fixture.dll"));
        try
        {
            nint source = NativeLibrary.GetExport(module, "fixture_nonleaf");
            nint add = NativeLibrary.GetExport(module, "original_add");
            nint data = NativeLibrary.GetExport(module, "original_data");
            nint sourceTable = RtlLookupFunctionEntry((ulong)source, out ulong sourceBase, 0);
            Check("MSVC nonleaf fixture has source .pdata, branch, stack and a native callee",
                sourceTable != 0 && sourceBase == (ulong)module && Call(source, 8) == 50 && Call(source, 25) == 72);
            int sourceLength = Marshal.ReadInt32(sourceTable, 4) - Marshal.ReadInt32(sourceTable);
            byte[] sourceCode = new byte[sourceLength];
            Marshal.Copy(source, sourceCode, 0, sourceCode.Length);
            nint unwind = module + Marshal.ReadInt32(sourceTable, 8);
            byte unwindVersion = Marshal.ReadByte(unwind);
            int prologueLength = Marshal.ReadByte(unwind, 1);
            Check("source unwind v1 flags zero has a prologue and stack operation",
                unwindVersion == 1 && prologueLength > 0 && Marshal.ReadByte(unwind, 2) > 0);

            using (OwnedNativeAdapters leaf = OwnedNativeAdapters.CreateLeaf(module, [0x8d, 0x41, 0x03]))
            {
                Check("stack-neutral leaf appended RET and executes from RX within module RVA",
                    Call(leaf.EntryPoint, 10) == 13 && leaf.CodeLength == 4 &&
                    Marshal.ReadByte(leaf.EntryPoint, 3) == 0xc3 &&
                    RegionAt(leaf.EntryPoint).Protect == PageExecuteRead &&
                    (ulong)leaf.EntryPoint - (ulong)module <= uint.MaxValue &&
                    RtlLookupFunctionEntry((ulong)leaf.EntryPoint, out _, 0) == 0);
            }

            using (OwnedNativeAdapters tail = OwnedNativeAdapters.CreateTailCall(module, add))
                Check("absolute tail jump preserves arguments and native return", Call(tail.EntryPoint, 10) == 12);

            TestGuardedLeaf(module);

            byte[] relativeTail = [0x83, 0xc1, 5, 0xe9, 0, 0, 0, 0];
            BinaryPrimitives.WriteInt32LittleEndian(relativeTail.AsSpan(4), checked((int)(add - (source + relativeTail.Length))));
            using (OwnedNativeAdapters relocatedTail = OwnedNativeAdapters.CreateRelocatedLeaf(module, source, relativeTail))
                Check("Iced relocates an immediate-argument prefix and its direct tail jump",
                    Call(relocatedTail.EntryPoint, 10) == 17 && Call(add, 10) == 12);

            ExpectThrows<ArgumentException>("reject non-executable tail target", () =>
                OwnedNativeAdapters.CreateTailCall(module, data));
            ExpectThrows<ArgumentException>("reject leaf that changes RSP", () =>
                OwnedNativeAdapters.CreateLeaf(module, [0x48, 0x83, 0xec, 0x08]));
            ExpectThrows<ArgumentException>("reject relocated leaf without outward tail jump", () =>
                OwnedNativeAdapters.CreateRelocatedLeaf(module, source, [0x90, 0xc3]));
            ExpectThrows<ArgumentException>("reject source larger than native adapter bound", () =>
                OwnedNativeAdapters.CreateLeaf(module, new byte[65537]));
            ExpectThrows<BadImageFormatException>("reject interior nonleaf clone source", () =>
                OwnedNativeAdapters.CloneFunction(module, source + 1));
            ExpectThrows<ArgumentException>("reject clone patch outside source bounds", () =>
                OwnedNativeAdapters.CloneFunction(module, source, new Dictionary<int, byte[]> { [sourceLength] = [0x90] }));
            ExpectThrows<ArgumentException>("reject clone patch inside unwind prologue", () =>
                OwnedNativeAdapters.CloneFunction(module, source, new Dictionary<int, byte[]> { [0] = [0x90] }));
            SetFixtureData(unwind, 1, () => Marshal.WriteByte(unwind, 1 | (4 << 3)));
            try
            {
                ExpectThrows<NotSupportedException>("reject chained unwind metadata", () =>
                    OwnedNativeAdapters.CloneFunction(module, source));
            }
            finally
            {
                SetFixtureData(unwind, 1, () => Marshal.WriteByte(unwind, unwindVersion));
            }

            nint clonedAddress;
            using (OwnedNativeAdapters cloned = OwnedNativeAdapters.CloneFunction(module, source))
            {
                clonedAddress = cloned.EntryPoint;
                nint cloneTable = RtlLookupFunctionEntry((ulong)clonedAddress, out ulong cloneBase, 0);
                Check("Windows locates the clone's registered .pdata with exact executable range",
                    cloneBase == (ulong)clonedAddress && cloneTable != 0 && cloneTable != sourceTable &&
                    Marshal.ReadInt32(cloneTable) == 0 && Marshal.ReadInt32(cloneTable, 4) == cloned.CodeLength &&
                    RtlLookupFunctionEntry((ulong)clonedAddress + (uint)cloned.CodeLength - 1, out _, 0) == cloneTable);
                Check("nonleaf relocation is RX and stays within both positive RVA and near bounds",
                    RegionAt(clonedAddress).Protect == PageExecuteRead &&
                    (ulong)clonedAddress - (ulong)module <= uint.MaxValue &&
                    Math.Abs((long)clonedAddress - (long)source) <= int.MaxValue);
                byte[] clonedPrologue = new byte[prologueLength];
                Marshal.Copy(clonedAddress, clonedPrologue, 0, prologueLength);
                Check("clone prologue bytes are exact and native call and RIP-relative data remain correct",
                    clonedPrologue.AsSpan().SequenceEqual(sourceCode.AsSpan(0, prologueLength)) &&
                    Call(clonedAddress, 8) == Call(source, 8) && Call(clonedAddress, 25) == Call(source, 25));
                using (ExportAliases aliases = ExportAliases.Install(module,
                    new Dictionary<string, string> { ["cloned_fixture"] = "fixture_nonleaf" },
                    new Dictionary<string, nint> { ["cloned_fixture"] = clonedAddress }))
                    Check("clone is callable via a temporary EAT alias and original export stays put",
                        NativeLibrary.GetExport(module, "cloned_fixture") == clonedAddress &&
                        NativeLibrary.GetExport(module, "fixture_nonleaf") == source && Call(clonedAddress, 25) == 72);
                Check("clone alias is unpublished before executable storage disposal",
                    !NativeLibrary.TryGetExport(module, "cloned_fixture", out _) && Call(clonedAddress, 8) == 50);
            }
            Check("clone disposal unregisters .pdata then releases RX allocation",
                RtlLookupFunctionEntry((ulong)clonedAddress, out _, 0) == 0 && RegionAt(clonedAddress).State == MemFree);

            var reader = new ByteArrayCodeReader(sourceCode);
            var decoder = Decoder.Create(64, reader);
            decoder.IP = (ulong)source;
            int callOffset = -1;
            int branchOffset = -1;
            int branchLength = 0;
            while (reader.CanReadByte)
            {
                decoder.Decode(out Instruction instruction);
                int offset = checked((int)(instruction.IP - (ulong)source));
                if (instruction.FlowControl == FlowControl.Call && instruction.NearBranchTarget == (ulong)add)
                    callOffset = offset;
                if (instruction.FlowControl == FlowControl.ConditionalBranch)
                {
                    branchOffset = offset;
                    branchLength = instruction.Length;
                }
            }
            Check("fixture has a direct arithmetic callee and a conditional branch beyond the prologue",
                callOffset >= prologueLength && branchOffset >= prologueLength && branchLength >= 2);
            ExpectThrows<ArgumentException>("reject patch split across original instruction bytes", () =>
                OwnedNativeAdapters.CloneFunction(module, source, new Dictionary<int, byte[]> { [callOffset + 1] = [0x90] }));
            ExpectThrows<ArgumentException>("reject overlapping clone patches", () =>
                OwnedNativeAdapters.CloneFunction(module, source, new Dictionary<int, byte[]>
                {
                    [callOffset] = [0x89, 0xc8, 0x90, 0x90, 0x90],
                    [callOffset + 1] = [0x90]
                }));
            using (OwnedNativeAdapters revised = OwnedNativeAdapters.CloneFunction(module, source,
                new Dictionary<int, byte[]> { [callOffset] = [0x89, 0xc8, 0x90, 0x90, 0x90] }))
                Check("owned clone accepts an equal-length arithmetic substitution and preserves source calls",
                    Call(revised.EntryPoint, 8) == 48 && Call(revised.EntryPoint, 25) == 70 &&
                    Call(source, 8) == 50 && Call(source, 25) == 72);
            byte[] nops = new byte[branchLength];
            Array.Fill(nops, (byte)0x90);
            using (OwnedNativeAdapters revisedBranch = OwnedNativeAdapters.CloneFunction(module, source,
                new Dictionary<int, byte[]> { [branchOffset] = nops }))
                Check("owned clone accepts a same-length conditional-branch substitution",
                    Call(revisedBranch.EntryPoint, 8) == 55 && Call(revisedBranch.EntryPoint, 25) == 72);
            byte[] sourceEnd = new byte[sourceLength];
            Marshal.Copy(source, sourceEnd, 0, sourceEnd.Length);
            Check("native adapter activity preserves all original source bytes",
                sourceCode.AsSpan().SequenceEqual(sourceEnd) &&
                RtlLookupFunctionEntry((ulong)source, out _, 0) == sourceTable);
            TestPrefixedPrologue(module);
        }
        finally
        {
            NativeLibrary.Free(module);
        }
    }

    private static void TestPrefixedPrologue(nint module)
    {
        nint source = NativeLibrary.GetExport(module, "fixture_prefixed_prologue");
        nint table = RtlLookupFunctionEntry((ulong)source, out ulong imageBase, 0);
        Check("MASM prefixed function has an original unwind entry", table != 0 && imageBase == (ulong)module);
        nint unwind = module + Marshal.ReadInt32(table, 8);
        byte[] original = new byte[Marshal.ReadByte(unwind, 1)];
        Marshal.Copy(source, original, 0, original.Length);
        Check("MASM prologue uses a redundant REX prefix before PUSH with recorded unwind offsets",
            original.AsSpan().SequenceEqual(new byte[] { 0x40, 0x53, 0x48, 0x83, 0xec, 0x20 }) &&
            Marshal.ReadByte(unwind, 4) == 6 && Marshal.ReadByte(unwind, 6) == 2 && Call(source, 11) == 24);
        using (OwnedNativeAdapters clone = OwnedNativeAdapters.CloneFunction(module, source))
        {
            byte[] copied = new byte[original.Length];
            Marshal.Copy(clone.EntryPoint, copied, 0, copied.Length);
            nint relocatedTable = RtlLookupFunctionEntry((ulong)clone.EntryPoint + 2, out ulong relocatedBase, 0);
            Check("Windows associates the copied prefix with the relocated unwind entry",
                relocatedTable != 0 && relocatedBase == (ulong)clone.EntryPoint);
            nint relocatedUnwind = clone.EntryPoint + Marshal.ReadInt32(relocatedTable, 8);
            Check("redundant source prefix, unwind offsets and native result survive relocation",
                copied.AsSpan().SequenceEqual(original) &&
                Marshal.ReadByte(relocatedUnwind, 4) == 6 && Marshal.ReadByte(relocatedUnwind, 6) == 2 &&
                Call(clone.EntryPoint, 11) == 24);
        }
        nint prologueLength = unwind + 1;
        SetFixtureData(prologueLength, 1, () => Marshal.WriteByte(prologueLength, 1));
        try
        {
            ExpectThrows<BadImageFormatException>("reject unwind prologue boundary through a prefixed instruction", () =>
                OwnedNativeAdapters.CloneFunction(module, source));
        }
        finally
        {
            SetFixtureData(prologueLength, 1, () => Marshal.WriteByte(prologueLength, checked((byte)original.Length)));
        }
        nint relative = NativeLibrary.GetExport(module, "fixture_relative_prologue");
        ExpectThrows<NotSupportedException>("reject copying an IP-relative prologue", () =>
            OwnedNativeAdapters.CloneFunction(module, relative));
        nint incomingBranch = NativeLibrary.GetExport(module, "fixture_branch_into_prologue");
        ExpectThrows<NotSupportedException>("reject body branch back into copied prologue", () =>
            OwnedNativeAdapters.CloneFunction(module, incomingBranch));
    }

    private static unsafe void TestGuardedLeaf(nint module)
    {
        byte[] code =
        [
            0x48, 0x85, 0xc9,       // test rcx, rcx
            0x74, 0x05,             // je null_result
            0x48, 0x8b, 0x41, 0x08, // mov rax, [rcx+8]
            0xc3,                   // ret
            0x31, 0xc0,             // null_result: xor eax, eax
            0xc3                    // ret
        ];
        nint* payload = stackalloc nint[2];
        payload[1] = 578;
        using (OwnedNativeAdapters guarded = OwnedNativeAdapters.CreateLeafFunction(module, code))
        {
            var invoke = (delegate* unmanaged<nint, nint>)guarded.EntryPoint;
            Check("guarded leaf returns owned data or zero on null through separate RET paths",
                invoke((nint)payload) == 578 && invoke(0) == 0 &&
                RegionAt(guarded.EntryPoint).Protect == PageExecuteRead);
        }
        ExpectThrows<ArgumentException>("reject guarded leaf branch into an instruction body", () =>
            OwnedNativeAdapters.CreateLeafFunction(module, [0xeb, 0xff, 0xc3]));
        ExpectThrows<ArgumentException>("reject guarded leaf branch outside its code", () =>
            OwnedNativeAdapters.CreateLeafFunction(module, [0xeb, 0x06, 0xc3]));
        ExpectThrows<ArgumentException>("reject guarded leaf cycle", () =>
            OwnedNativeAdapters.CreateLeafFunction(module, [0xeb, 0xfe, 0xc3]));
        ExpectThrows<ArgumentException>("reject guarded leaf fallthrough", () =>
            OwnedNativeAdapters.CreateLeafFunction(module, [0x90]));
        ExpectThrows<ArgumentException>("reject guarded leaf nested call", () =>
            OwnedNativeAdapters.CreateLeafFunction(module, [0xe8, 0, 0, 0, 0, 0xc3]));
        ExpectThrows<ArgumentException>("reject guarded leaf stack mutation", () =>
            OwnedNativeAdapters.CreateLeafFunction(module, [0x50, 0xc3]));
        ExpectThrows<ArgumentException>("reject guarded leaf write to a stack address", () =>
            OwnedNativeAdapters.CreateLeafFunction(module, [0x48, 0x89, 0x04, 0x24, 0xc3]));
    }

    private static void Check(string label, bool condition)
    {
        if (!condition)
            throw new InvalidOperationException($"FAILED: {label}");
        passed++;
        Console.WriteLine($"PASS {label}");
    }

    private static void ExpectThrows<T>(string label, Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            Check(label, true);
            return;
        }
        throw new InvalidOperationException($"FAILED: {label} (expected {typeof(T).Name})");
    }

    private static unsafe int Call(nint address, int value) =>
        ((delegate* unmanaged<int, int>)address)(value);

    private static nint DirectorySlot(nint module)
    {
        int pe = Marshal.ReadInt32(module, 60);
        return module + pe + 24 + 112;
    }

    private static void SetDirectory(nint slot, long value) =>
        SetFixtureData(slot, 8, () => Marshal.WriteInt64(slot, value));

    private static void SetFixtureData(nint address, nuint length, Action write)
    {
        if (!VirtualProtect(address, length, PageReadWrite, out uint protection))
            throw new InvalidOperationException("The fixture header could not be made writable.");
        try
        {
            write();
        }
        finally
        {
            if (!VirtualProtect(address, length, protection, out _))
                throw new InvalidOperationException("The fixture header protection could not be restored.");
        }
    }

    private static long PackDirectory(uint rva, uint size) => unchecked((long)(((ulong)size << 32) | rva));
    private static uint DirectoryRva(long pair) => unchecked((uint)pair);
    private static uint DirectorySize(long pair) => unchecked((uint)(pair >> 32));

    private static unsafe MemoryInfo RegionAt(nint address)
    {
        if (VirtualQuery(address, out MemoryInfo info, (nuint)sizeof(MemoryInfo)) != (nuint)sizeof(MemoryInfo))
            throw new InvalidOperationException("Windows did not return memory protection information.");
        return info;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport(Fixture, EntryPoint = "A_add", ExactSpelling = true)]
    private static extern int CanonicalAdd(int value);

    [DllImport(Fixture, EntryPoint = "B_adapted", ExactSpelling = true)]
    private static extern int CanonicalAdapted(int value);

    [DllImport("kernel32.dll", EntryPoint = "GetProcAddress", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern nint GetProcAddressByName(nint module, string name);

    [DllImport("kernel32.dll", EntryPoint = "GetProcAddress", ExactSpelling = true)]
    private static extern nint GetProcAddressByOrdinal(nint module, nint ordinal);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualProtect(nint address, nuint size, uint protection, out uint oldProtection);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nuint VirtualQuery(nint address, out MemoryInfo info, nuint length);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern nint RtlLookupFunctionEntry(ulong controlPc, out ulong imageBase, nint history);
}
