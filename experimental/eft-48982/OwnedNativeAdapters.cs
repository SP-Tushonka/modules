using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Iced.Intel;

namespace SPTushonka.NativeCompatibility;

/// <summary>Owns one executable x64 adapter near a DLL in the current process.</summary>
/// <remarks>
/// The caller must unpublish the adapter and finish all active calls and cached bindings before
/// disposing it. The supplied bytes, target ABI, position independence and target lifetimes are
/// the caller's responsibility.
/// </remarks>
public sealed unsafe class OwnedNativeAdapters : IDisposable
{
    private const int MaxSourceBytes = 65536;
    private const int MaxInstructionBytes = 15;
    private const int MaxGuardInstructions = 128;
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint MemImage = 0x1000000;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteRead = 0x20;
    private const uint PageGuard = 0x100;
    private const ulong AddressRequirements = 1;
    private readonly object sync = new();
    private nint module;
    private nint address;
    private nint functionTable;

    private OwnedNativeAdapters(nint module, nint address)
    {
        this.module = module;
        this.address = address;
    }

    public nint EntryPoint
    {
        get
        {
            lock (sync)
                return address != 0 ? address : throw new ObjectDisposedException(nameof(OwnedNativeAdapters));
        }
    }

    public int CodeLength { get; private set; }

    /// <summary>Places a straight-line, stack-neutral byte body followed by a near return.</summary>
    public static OwnedNativeAdapters CreateLeaf(nint module, byte[] body, nint originalIp = 0)
    {
        ArgumentNullException.ThrowIfNull(body);
        List<Instruction> prefix = DecodeLeaf(body, originalIp);
        return CreateStub(module, prefix, originalIp, [0xc3]);
    }

    /// <summary>Places a complete stack-neutral leaf with local branches and plain near returns.</summary>
    public static OwnedNativeAdapters CreateLeafFunction(nint module, byte[] fullCode)
    {
        ArgumentNullException.ThrowIfNull(fullCode);
        if (fullCode.Length == 0 || fullCode.Length > MaxGuardInstructions * MaxInstructionBytes)
            throw new ArgumentException("The guarded leaf code size is outside the supported bounds.", nameof(fullCode));
        List<Instruction> instructions = Decode(fullCode, 0);
        if (instructions.Count > MaxGuardInstructions)
            throw new ArgumentException("The guarded leaf has too many instructions.", nameof(fullCode));
        ValidateGuardedLeaf(instructions, fullCode);
        return CreateStub(module, instructions, 0, []);
    }

    /// <summary>
    /// Places an optional stack-neutral prefix followed by a tail jump to an executable address.
    /// Supply the original IP when copied prefix bytes contain a RIP-relative data reference.
    /// </summary>
    public static OwnedNativeAdapters CreateTailCall(nint module, nint target, byte[]? prefix = null,
        nint originalIp = 0)
    {
        ValidatePlatform();
        RequireExecutable(target, nameof(target));
        byte[] suffix = [0xff, 0x25, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt64LittleEndian(suffix.AsSpan(6), (ulong)target);
        return CreateStub(module, DecodeLeaf(prefix ?? [], originalIp), originalIp, suffix);
    }

    /// <summary>Relocates stack-neutral source bytes ending with a direct tail jump.</summary>
    public static OwnedNativeAdapters CreateRelocatedLeaf(nint module, nint originalSourceIp, byte[] bytes)
    {
        ValidatePlatform();
        ArgumentNullException.ThrowIfNull(bytes);
        if (originalSourceIp <= 0)
            throw new ArgumentOutOfRangeException(nameof(originalSourceIp));
        List<Instruction> instructions = Decode(bytes, (ulong)originalSourceIp);
        if (instructions.Count == 0)
            throw new ArgumentException("A relocated leaf needs a final jump.", nameof(bytes));
        Instruction tail = instructions[^1];
        if (tail.FlowControl != FlowControl.UnconditionalBranch || tail.Op0Kind != OpKind.NearBranch64 ||
            (tail.NearBranchTarget >= (ulong)originalSourceIp &&
             tail.NearBranchTarget < (ulong)originalSourceIp + (uint)bytes.Length))
            throw new ArgumentException("The final instruction must be a direct jump out of the source bytes.", nameof(bytes));
        RequireExecutable(checked((nint)tail.NearBranchTarget), nameof(bytes));
        ValidateLeafBody(CollectionsMarshal.AsSpan(instructions)[..^1], originalSourceIp);
        return CreateStub(module, instructions, originalSourceIp, []);
    }

    /// <summary>
    /// Clones one function covered by version-one, flag-zero unwind metadata. Optional patches
    /// replace same-length source ranges bounded by original instruction boundaries.
    /// </summary>
    public static OwnedNativeAdapters CloneFunction(nint module, nint sourceEntry,
        IReadOnlyDictionary<int, byte[]>? patches = null)
    {
        nint retained = RetainModule(module);
        OwnedNativeAdapters? owned = null;
        try
        {
            SourceFunction source = ReadSourceFunction(module, sourceEntry);
            List<Instruction> instructions = Decode(source.Code, (ulong)sourceEntry);
            if (patches is { Count: > 0 })
                instructions = ApplyPatches(source, (ulong)sourceEntry, instructions, patches);
            ValidateCloneInstructions(instructions, (ulong)sourceEntry, source.Code.Length);
            int bodyIndex = ValidateCopyablePrologue(instructions, (ulong)sourceEntry, source.Unwind[1]);

            int capacity = checked(instructions.Count * MaxInstructionBytes + 3 +
                source.Unwind.Length + sizeof(RuntimeFunction));
            nint allocated = AllocateNear(module, sourceEntry, capacity);
            owned = new OwnedNativeAdapters(retained, allocated);
            int prologueSize = source.Unwind[1];
            // Re-encoding equivalent prologue instructions can move unwind operation offsets.
            List<Instruction> body = instructions.GetRange(bodyIndex, instructions.Count - bodyIndex);
            byte[] relocatedBody = Encode(body, allocated + prologueSize);
            byte[] relocated = new byte[checked(prologueSize + relocatedBody.Length)];
            source.Code.AsSpan(0, prologueSize).CopyTo(relocated);
            relocatedBody.AsSpan().CopyTo(relocated.AsSpan(prologueSize));
            ValidatePrologue(source, instructions, relocated, (ulong)sourceEntry, (ulong)allocated);

            int unwindOffset = Align4(relocated.Length);
            int tableOffset = unwindOffset + source.Unwind.Length;
            if (tableOffset + sizeof(RuntimeFunction) > capacity)
                throw new InvalidOperationException("The relocated block exceeds its reserved capacity.");
            var memory = new Span<byte>((void*)allocated, capacity);
            relocated.AsSpan().CopyTo(memory);
            source.Unwind.AsSpan().CopyTo(memory[unwindOffset..]);
            nint table = allocated + tableOffset;
            *(RuntimeFunction*)table = new RuntimeFunction
            {
                Begin = 0,
                End = (uint)relocated.Length,
                Unwind = (uint)unwindOffset
            };

            owned.MakeExecutable(capacity, relocated.Length);
            if (!RtlAddFunctionTable(table, 1, (ulong)allocated))
                throw new InvalidOperationException("RtlAddFunctionTable rejected the relocated unwind entry.");
            owned.functionTable = table;
            owned.VerifyFunctionTable();
            return owned;
        }
        catch (Exception error)
        {
            CleanFailedCreation(owned, retained, error);
            throw;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (functionTable != 0)
            {
                if (!RtlDeleteFunctionTable(functionTable))
                    throw new InvalidOperationException("RtlDeleteFunctionTable failed. Adapter memory was retained.");
                functionTable = 0;
            }
            if (address != 0)
            {
                if (!VirtualFree(address, 0, MemRelease))
                    throw Failure(nameof(VirtualFree));
                address = 0;
            }
            if (module != 0)
            {
                if (!FreeLibrary(module))
                    throw Failure(nameof(FreeLibrary));
                module = 0;
            }
        }
    }

    private static OwnedNativeAdapters CreateStub(nint module, List<Instruction> prefix, nint originalIp,
        byte[] suffix)
    {
        nint retained = RetainModule(module);
        OwnedNativeAdapters? owned = null;
        try
        {
            int capacity = checked(prefix.Count * MaxInstructionBytes + suffix.Length);
            nint allocated = AllocateNear(module, originalIp != 0 ? originalIp : module, capacity);
            owned = new OwnedNativeAdapters(retained, allocated);
            byte[] code = prefix.Count == 0 ? [] : Encode(prefix, allocated);
            int length = checked(code.Length + suffix.Length);
            var memory = new Span<byte>((void*)allocated, capacity);
            code.AsSpan().CopyTo(memory);
            suffix.AsSpan().CopyTo(memory[code.Length..]);
            owned.MakeExecutable(capacity, length);
            return owned;
        }
        catch (Exception error)
        {
            CleanFailedCreation(owned, retained, error);
            throw;
        }
    }

    private void MakeExecutable(int capacity, int codeLength)
    {
        if (!VirtualProtect(address, (nuint)capacity, PageExecuteRead, out _))
            throw Failure(nameof(VirtualProtect));
        if (!FlushInstructionCache(GetCurrentProcess(), address, (nuint)codeLength))
            throw Failure(nameof(FlushInstructionCache));
        CodeLength = codeLength;
    }

    private void VerifyFunctionTable()
    {
        ulong start = (ulong)address;
        nint first = RtlLookupFunctionEntry(start, out ulong firstBase, 0);
        nint last = RtlLookupFunctionEntry(start + (uint)CodeLength - 1, out ulong lastBase, 0);
        if (first != functionTable || last != functionTable || firstBase != start || lastBase != start ||
            RtlLookupFunctionEntry(start + (uint)CodeLength, out _, 0) == functionTable)
            throw new InvalidOperationException("Windows did not find the registered adapter unwind range.");
    }

    private static void CleanFailedCreation(OwnedNativeAdapters? owned, nint retained, Exception originalError)
    {
        try
        {
            if (owned is not null)
                owned.Dispose();
            else if (!FreeLibrary(retained))
                throw Failure(nameof(FreeLibrary));
        }
        catch (Exception cleanupError)
        {
            throw new AggregateException(originalError, cleanupError);
        }
    }

    private static List<Instruction> DecodeLeaf(byte[] bytes, nint originalIp)
    {
        if (originalIp < 0)
            throw new ArgumentOutOfRangeException(nameof(originalIp));
        List<Instruction> instructions = Decode(bytes, (ulong)originalIp);
        ValidateLeafBody(CollectionsMarshal.AsSpan(instructions), originalIp);
        return instructions;
    }

    private static void ValidateLeafBody(ReadOnlySpan<Instruction> instructions, nint originalIp)
    {
        var infoFactory = new InstructionInfoFactory();
        foreach (Instruction instruction in instructions)
            ValidateLeafInstruction(instruction, originalIp, infoFactory);
    }

    private static void ValidateLeafInstruction(in Instruction instruction, nint originalIp,
        InstructionInfoFactory infoFactory)
    {
        if (instruction.FlowControl != FlowControl.Next || instruction.IsStackInstruction ||
            (instruction.IsIPRelativeMemoryOperand && originalIp == 0))
            throw new ArgumentException("The leaf body must be straight-line, stack-neutral and relocatable.", nameof(instruction));
        ref readonly InstructionInfo info = ref infoFactory.GetInfo(instruction);
        foreach (UsedRegister register in info.GetUsedRegisters())
        {
            if (Writes(register.Access) && !IsVolatileRegister(register.Register))
                throw new ArgumentException("The leaf body writes a nonvolatile or unsupported register.", nameof(instruction));
        }
        foreach (UsedMemory memory in info.GetUsedMemory())
        {
            if (Writes(memory.Access) && memory.Base.GetFullRegister() is Register.RSP or Register.RBP)
                throw new ArgumentException("The leaf body writes through the stack or frame pointer.", nameof(instruction));
        }
    }

    private static void ValidateGuardedLeaf(List<Instruction> instructions, byte[] code)
    {
        var indices = new Dictionary<ulong, int>();
        for (int index = 0; index < instructions.Count; index++)
            indices.Add(instructions[index].IP, index);
        var edges = new (int Next, int Jump)[instructions.Count];
        var infoFactory = new InstructionInfoFactory();
        for (int index = 0; index < instructions.Count; index++)
        {
            Instruction instruction = instructions[index];
            switch (instruction.FlowControl)
            {
                case FlowControl.Next:
                    ValidateLeafInstruction(instruction, 0, infoFactory);
                    edges[index] = (index + 1, -1);
                    break;
                case FlowControl.Return when instruction.Length == 1 && code[(int)instruction.IP] == 0xc3:
                    edges[index] = (-1, -1);
                    break;
                case FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch
                    when instruction.Op0Kind == OpKind.NearBranch64 && !instruction.IsStackInstruction &&
                        indices.TryGetValue(instruction.NearBranchTarget, out int jump):
                    edges[index] = (instruction.FlowControl == FlowControl.ConditionalBranch ? index + 1 : -1, jump);
                    break;
                default:
                    throw new ArgumentException("The leaf may use only stack-neutral instructions, local direct branches and plain RET.", nameof(code));
            }
        }
        byte[] state = new byte[instructions.Count];
        Visit(0);

        void Visit(int index)
        {
            if (index == -1)
                return;
            if (index >= edges.Length)
                throw new ArgumentException("A guarded leaf path falls through the byte range.", nameof(code));
            if (state[index] == 1)
                throw new ArgumentException("The guarded leaf has a cycle that can avoid returning.", nameof(code));
            if (state[index] == 2)
                return;
            state[index] = 1;
            Visit(edges[index].Next);
            Visit(edges[index].Jump);
            state[index] = 2;
        }
    }

    private static bool IsVolatileRegister(Register register)
    {
        Register full = register.GetFullRegister();
        return full is Register.RAX or Register.RCX or Register.RDX or Register.R8 or Register.R9 or
            Register.R10 or Register.R11 or >= Register.ZMM0 and <= Register.ZMM5;
    }

    private static bool Writes(OpAccess access) => access is OpAccess.Write or OpAccess.CondWrite or
        OpAccess.ReadWrite or OpAccess.ReadCondWrite;

    private static List<Instruction> Decode(byte[] bytes, ulong ip)
    {
        if (bytes.Length > MaxSourceBytes)
            throw new ArgumentException($"Adapter source bytes exceed {MaxSourceBytes}.", nameof(bytes));
        var reader = new ByteArrayCodeReader(bytes);
        var decoder = Decoder.Create(64, reader);
        decoder.IP = ip;
        var instructions = new List<Instruction>();
        while (reader.CanReadByte)
        {
            decoder.Decode(out Instruction instruction);
            if (instruction.IsInvalid)
                throw new BadImageFormatException("An adapter instruction is invalid or truncated.");
            instructions.Add(instruction);
        }
        return instructions;
    }

    private static void ValidateCloneInstructions(List<Instruction> instructions, ulong start, int size)
    {
        ulong end = start + (uint)size;
        var starts = new HashSet<ulong>(instructions.Select(instruction => instruction.IP));
        foreach (Instruction instruction in instructions)
        {
            if (instruction.IsIPRelativeMemoryOperand && instruction.IPRelativeMemoryAddress >= start &&
                instruction.IPRelativeMemoryAddress < end)
                throw new NotSupportedException("The clone contains in-function IP-relative storage.");
            if (instruction.FlowControl == FlowControl.IndirectBranch)
                throw new NotSupportedException("The clone contains an indirect branch with an unchecked destination.");
            if (instruction.Op0Kind == OpKind.NearBranch64 && instruction.NearBranchTarget >= start &&
                instruction.NearBranchTarget < end && !starts.Contains(instruction.NearBranchTarget))
                throw new BadImageFormatException("A branch points into the middle of a source instruction.");
        }
        if (instructions[^1].FlowControl is not (FlowControl.Return or FlowControl.UnconditionalBranch or FlowControl.Interrupt))
            throw new NotSupportedException("The cloned function would fall through its registered range.");
    }

    private static int ValidateCopyablePrologue(List<Instruction> instructions, ulong start, int size)
    {
        ulong end = start + (uint)size;
        int bodyIndex = 0;
        while (bodyIndex < instructions.Count && instructions[bodyIndex].IP < end)
        {
            Instruction instruction = instructions[bodyIndex++];
            if (instruction.NextIP > end)
                throw new BadImageFormatException("The unwind prologue splits a decoded instruction.");
            if (instruction.FlowControl != FlowControl.Next || instruction.IsIPRelativeMemoryOperand)
                throw new NotSupportedException("The unwind prologue is not position-independent, straight-line code.");
        }
        if (bodyIndex == instructions.Count || instructions[bodyIndex].IP != end)
            throw new BadImageFormatException("The unwind prologue does not end at the function body.");

        for (int index = bodyIndex; index < instructions.Count; index++)
        {
            Instruction instruction = instructions[index];
            if (instruction.Op0Kind == OpKind.NearBranch64 && instruction.NearBranchTarget >= start &&
                instruction.NearBranchTarget < end)
                throw new NotSupportedException("The function body branches into the copied unwind prologue.");
        }
        return bodyIndex;
    }

    private static List<Instruction> ApplyPatches(SourceFunction source, ulong start, List<Instruction> instructions,
        IReadOnlyDictionary<int, byte[]> patches)
    {
        int priorEnd = source.Unwind[1];
        var boundaries = new HashSet<int>(instructions.Select(instruction => (int)(instruction.IP - start)))
        {
            source.Code.Length
        };
        byte[] revised = (byte[])source.Code.Clone();
        foreach (var (offset, bytes) in patches.OrderBy(patch => patch.Key))
        {
            if (offset < priorEnd || offset >= revised.Length || bytes is null || bytes.Length == 0 ||
                bytes.Length > revised.Length - offset)
                throw new ArgumentException("A clone patch overlaps the prologue, another patch, or the source bounds.", nameof(patches));
            int end = offset + bytes.Length;
            if (!boundaries.Contains(offset) || !boundaries.Contains(end))
                throw new ArgumentException("A clone patch must start and end at original instruction boundaries.", nameof(patches));
            // Decode each replacement in isolation so a truncated encoding cannot consume later instructions.
            Decode(bytes, start + (uint)offset);
            bytes.AsSpan().CopyTo(revised.AsSpan(offset));
            priorEnd = end;
        }
        return Decode(revised, start);
    }

    private static byte[] Encode(List<Instruction> instructions, nint address)
    {
        var writer = new ByteWriter();
        var block = new InstructionBlock(writer, instructions, (ulong)address);
        const BlockEncoderOptions options = BlockEncoderOptions.ReturnNewInstructionOffsets | BlockEncoderOptions.ReturnRelocInfos;
        if (!BlockEncoder.TryEncode(64, block, out string? error, out BlockEncoderResult result, options))
            throw new NotSupportedException($"Iced could not relocate the adapter: {error}");
        if (result.NewInstructionOffsets.Contains(uint.MaxValue) || result.RelocInfos is { Count: > 0 })
            throw new NotSupportedException("The relocation requires expanded instructions or inline address storage.");
        return writer.Bytes.ToArray();
    }

    private static void ValidatePrologue(SourceFunction source, List<Instruction> original, byte[] updated,
        ulong oldAddress, ulong newAddress)
    {
        int prologueSize = source.Unwind[1];
        if (updated.Length < prologueSize ||
            !updated.AsSpan(0, prologueSize).SequenceEqual(source.Code.AsSpan(0, prologueSize)))
            throw new NotSupportedException("Relocation changed the source unwind prologue bytes.");
        var prologue = new ByteArrayCodeReader(updated);
        var decoder = Decoder.Create(64, prologue);
        decoder.IP = newAddress;
        var boundaries = new HashSet<int> { 0 };
        for (int index = 0; index < original.Count && original[index].IP - oldAddress < (uint)prologueSize; index++)
        {
            Instruction before = original[index];
            int offset = (int)(before.IP - oldAddress);
            decoder.Decode(out Instruction after);
            if (after.IP - newAddress != (uint)offset || before.Length != after.Length ||
                before.Code != after.Code || offset + before.Length > prologueSize)
                throw new NotSupportedException("Relocation changed an unwind prologue instruction offset or length.");
            boundaries.Add(offset + before.Length);
        }
        if (!boundaries.Contains(prologueSize))
            throw new BadImageFormatException("The unwind prologue does not end on a decoded instruction boundary.");
        ValidateUnwindCodes(source.Unwind, boundaries);
    }

    private static void ValidateUnwindCodes(byte[] unwind, HashSet<int> boundaries)
    {
        int slots = unwind[2];
        int priorOffset = unwind[1];
        for (int index = 0; index < slots;)
        {
            int offset = unwind[4 + index * 2];
            int operation = unwind[5 + index * 2] & 15;
            int info = unwind[5 + index * 2] >> 4;
            int consumed = operation switch
            {
                0 or 2 => 1,
                3 when info == 0 => 1,
                1 when info == 0 => 2,
                1 when info == 1 => 3,
                4 or 8 => 2,
                5 or 9 => 3,
                _ => throw new NotSupportedException("The unwind metadata contains an unsupported operation.")
            };
            if (offset == 0 || !boundaries.Contains(offset) || offset > priorOffset || consumed > slots - index)
                throw new BadImageFormatException("The unwind code table has invalid offsets or slot counts.");
            priorOffset = offset;
            index += consumed;
        }
    }

    private static SourceFunction ReadSourceFunction(nint module, nint entry)
    {
        if (!K32GetModuleInformation(GetCurrentProcess(), module, out ModuleInfo image, (uint)sizeof(ModuleInfo)))
            throw Failure(nameof(K32GetModuleInformation));
        ulong imageBase = (ulong)module;
        RequireImageRange(imageBase, image.Size, (ulong)entry, 1, executable: true);
        nint table = RtlLookupFunctionEntry((ulong)entry, out ulong owner, 0);
        if (table == 0 || owner != imageBase)
            throw new NotSupportedException("The source has no static x64 unwind entry in the specified module.");
        RequireImageRange(imageBase, image.Size, (ulong)table, sizeof(RuntimeFunction));
        RuntimeFunction source = *(RuntimeFunction*)table;
        ulong original = imageBase + source.Begin;
        if (original != (ulong)entry || source.End <= source.Begin || source.Unwind == 0 ||
            (source.Unwind & 3) != 0 || source.End - source.Begin > MaxSourceBytes)
            throw new BadImageFormatException("The source has an invalid or unsupported runtime function range.");
        int size = (int)(source.End - source.Begin);
        RequireImageRange(imageBase, image.Size, original, size, executable: true);

        ulong unwindAddress = imageBase + source.Unwind;
        RequireImageRange(imageBase, image.Size, unwindAddress, 4);
        var header = new ReadOnlySpan<byte>((void*)unwindAddress, 4);
        if (header[0] != 1)
            throw new NotSupportedException("Only version-one, flag-zero unwind data is supported.");
        if (header[1] > size)
            throw new BadImageFormatException("The unwind prologue exceeds the source function.");
        int unwindSize = Align4(4 + header[2] * 2);
        RequireImageRange(imageBase, image.Size, unwindAddress, unwindSize);
        return new SourceFunction(
            new ReadOnlySpan<byte>((void*)original, size).ToArray(),
            new ReadOnlySpan<byte>((void*)unwindAddress, unwindSize).ToArray());
    }

    private static void RequireImageRange(ulong module, uint imageSize, ulong address, int size,
        bool executable = false)
    {
        if (address < module || address - module >= imageSize || (uint)size > imageSize - (address - module))
            throw new BadImageFormatException("Source code or unwind metadata exceeds its module.");
        ulong end = address + (uint)size;
        for (ulong position = address; position < end;)
        {
            MemoryInfo region = Query((nint)position);
            uint access = region.Protect & 0xff;
            ulong upper = checked((ulong)region.Base + (ulong)region.Length);
            bool readable = access is 0x02 or 0x04 or 0x08 or 0x20 or 0x40 or 0x80;
            if ((ulong)region.AllocationBase != module || region.Type != MemImage || region.State != MemCommit ||
                (region.Protect & PageGuard) != 0 || !readable || (executable && !IsExecutable(access)) ||
                position >= upper || (ulong)region.Base > position)
                throw new BadImageFormatException("Source code or unwind metadata is outside readable image pages.");
            position = upper;
        }
    }

    private static nint AllocateNear(nint module, nint origin, int capacity)
    {
        GetSystemInfo(out SystemInfo system);
        ulong granularity = system.AllocationGranularity;
        ulong moduleBase = (ulong)module;
        ulong original = (ulong)origin;
        ulong low = Math.Max(moduleBase + 1, original > int.MaxValue ? original - int.MaxValue : 0);
        ulong high = Math.Min(Math.Min(moduleBase + uint.MaxValue, original + int.MaxValue), (ulong)system.MaximumAddress);
        low = AlignUp(low, granularity);
        ulong end = (high + 1) / granularity * granularity;
        ulong size = AlignUp((uint)capacity, system.PageSize);
        if (end <= low || size > end - low)
            throw new ArgumentOutOfRangeException(nameof(origin), "No executable allocation range fits both module RVA and relative bounds.");

        var requirements = new MemoryAddressRequirements { Lowest = (nint)low, Highest = (nint)(end - 1) };
        var parameter = new MemoryExtendedParameter { Type = AddressRequirements, Value = (nint)(&requirements) };
        nint allocated = VirtualAlloc2(0, 0, (nuint)size, MemReserve | MemCommit, PageReadWrite, &parameter, 1);
        if (allocated == 0)
            throw Failure(nameof(VirtualAlloc2));
        return allocated;
    }

    private static ulong AlignUp(ulong value, ulong alignment) =>
        checked((value + alignment - 1) / alignment * alignment);
    private static int Align4(int value) => checked(value + 3) & ~3;

    private static void ValidatePlatform()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Native adapters require Windows x64.");
    }

    private static nint RetainModule(nint module)
    {
        ValidatePlatform();
        if (module <= 0)
            throw new ArgumentException("A loaded module base is required.", nameof(module));
        if (!GetModuleHandleExW(0x04, module, out nint retained))
            throw Failure(nameof(GetModuleHandleExW));
        if (retained == module)
            return retained;
        if (!FreeLibrary(retained))
            throw Failure(nameof(FreeLibrary));
        throw new ArgumentException("The supplied address is not a module base.", nameof(module));
    }

    private static void RequireExecutable(nint target, string parameter)
    {
        if (target > 0)
        {
            MemoryInfo region = Query(target);
            if (region.State == MemCommit && (region.Protect & PageGuard) == 0 &&
                IsExecutable(region.Protect & 0xff))
                return;
        }
        throw new ArgumentException("A target must be in committed executable memory.", parameter);
    }

    private static bool IsExecutable(uint access) => access is 0x10 or 0x20 or 0x40 or 0x80;

    private static MemoryInfo Query(nint address)
    {
        if (VirtualQuery(address, out MemoryInfo info, (nuint)sizeof(MemoryInfo)) != (nuint)sizeof(MemoryInfo))
            throw Failure(nameof(VirtualQuery));
        return info;
    }

    private static Win32Exception Failure(string operation)
    {
        int code = Marshal.GetLastPInvokeError();
        return new Win32Exception(code, $"{operation} failed (Win32 code {code}).");
    }

    private sealed class ByteWriter : CodeWriter
    {
        public List<byte> Bytes { get; } = new();
        public override void WriteByte(byte value) => Bytes.Add(value);
    }

    private sealed record SourceFunction(byte[] Code, byte[] Unwind);

    [StructLayout(LayoutKind.Sequential)]
    private struct RuntimeFunction
    {
        public uint Begin;
        public uint End;
        public uint Unwind;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModuleInfo
    {
        public nint Base;
        public uint Size;
        public nint Entry;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public nint Base;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort Partition;
        public nuint Length;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemInfo
    {
        public uint Architecture;
        public uint PageSize;
        public nint MinimumAddress;
        public nint MaximumAddress;
        public nuint ActiveProcessorMask;
        public uint NumberOfProcessors;
        public uint ProcessorType;
        public uint AllocationGranularity;
        public ushort ProcessorLevel;
        public ushort ProcessorRevision;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryAddressRequirements
    {
        public nint Lowest;
        public nint Highest;
        public nuint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryExtendedParameter
    {
        public ulong Type;
        public nint Value;
    }

    [DllImport("kernelbase.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint VirtualAlloc2(nint process, nint address, nuint size, uint allocation, uint protection,
        MemoryExtendedParameter* parameters, uint count);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void GetSystemInfo(out SystemInfo info);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleExW(uint flags, nint address, out nint module);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint module);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetModuleInformation(nint process, nint module, out ModuleInfo info, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nuint VirtualQuery(nint address, out MemoryInfo info, nuint length);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualProtect(nint address, nuint size, uint protection, out uint prior);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(nint address, nuint size, uint freeType);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushInstructionCache(nint process, nint address, nuint size);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern nint RtlLookupFunctionEntry(ulong controlPc, out ulong imageBase, nint history);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool RtlAddFunctionTable(nint table, uint count, ulong imageBase);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool RtlDeleteFunctionTable(nint table);
}
