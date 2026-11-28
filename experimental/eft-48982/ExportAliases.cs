using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SPTushonka.NativeCompatibility;

/// <summary>An owned, reversible PE32+ export directory for a DLL loaded into this process.</summary>
/// <remarks>
/// The caller must serialize installation and disposal with export lookups and all other edits to
/// the module headers. The allocation is immutable while published. Dispose before shutting down
/// the module. The caller retains replacement targets and must keep them callable for the lifetime
/// of the alias directory and of any cached bindings. A failed disposal retains ownership so it can
/// be retried.
/// </remarks>
public sealed unsafe class ExportAliases : IDisposable
{
    private const int DirectoryLength = 40;
    private const int CoffHeaderLength = 24;
    private const int Pe64DataDirectoriesOffset = 112;
    private const int SectionHeaderLength = 40;
    private const int InvalidAddress = 487;
    private const ushort Amd64 = 0x8664;
    private const ushort Dll = 0x2000;
    private const uint PageReadOnly = 0x02;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecute = 0x10;
    private const uint PageExecuteRead = 0x20;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageWriteCopy = 0x08;
    private const uint PageExecuteWriteCopy = 0x80;
    private const uint PageGuard = 0x100;
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint MemFree = 0x10000;
    private const uint MemImage = 0x1000000;
    private const uint GetModuleHandleExFromAddress = 0x04;
    private static readonly object Sync = new();
    private static readonly Dictionary<nint, ExportAliases> Active = new();

    private nint module;
    private nint allocation;
    private readonly nint slot;
    private readonly long originalDirectory;
    private readonly long replacementDirectory;
    private bool published;

    private ExportAliases(nint module, nint allocation, nint slot, long originalDirectory,
        long replacementDirectory, SortedDictionary<string, ushort> aliasOrdinals)
    {
        this.module = module;
        this.allocation = allocation;
        this.slot = slot;
        this.originalDirectory = originalDirectory;
        this.replacementDirectory = replacementDirectory;
        AliasOrdinals = new ReadOnlyDictionary<string, ushort>(aliasOrdinals);
    }

    /// <summary>The fresh biased Windows ordinal assigned to each added name.</summary>
    public IReadOnlyDictionary<string, ushort> AliasOrdinals { get; }

    /// <param name="module">The base address of a loaded x64 DLL.</param>
    /// <param name="aliases">New export names mapped to exact existing export names.</param>
    /// <param name="replacementTargets">
    /// Optional alias names mapped to caller-owned executable addresses for the expected native ABI.
    /// </param>
    public static ExportAliases Install(nint module, IReadOnlyDictionary<string, string> aliases,
        IReadOnlyDictionary<string, nint>? replacementTargets = null)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Export aliases require Windows x64.");
        ArgumentNullException.ThrowIfNull(aliases);
        if (module == 0)
            throw new ArgumentException("A loaded module is required.", nameof(module));
        if (aliases.Count == 0)
            throw new ArgumentException("At least one alias is required.", nameof(aliases));

        lock (Sync)
        {
            if (Active.ContainsKey(module))
                throw new InvalidOperationException("The module already has a published alias directory.");
            if (!GetModuleHandleExW(GetModuleHandleExFromAddress, module, out nint retainedModule))
                throw NativeFailure(nameof(GetModuleHandleExW));

            nint allocated = 0;
            ExportAliases? installation = null;
            try
            {
                if (retainedModule != module)
                    throw new ArgumentException("Supply the module base address.", nameof(module));

                OriginalExports original = ReadOriginal(module);
                var names = new SortedDictionary<string, ushort>(original.Names, StringComparer.Ordinal);
                var aliasOrdinals = new SortedDictionary<string, ushort>(StringComparer.Ordinal);
                var functions = new List<uint>(original.Functions);
                Dictionary<string, uint> replacementRvas = ValidateReplacements(module, original, aliases, replacementTargets);
                if ((ulong)original.OrdinalBase + (uint)functions.Count + (uint)aliases.Count - 1 > ushort.MaxValue)
                    throw new ArgumentException("The alias ordinals exceed the Windows ordinal range.", nameof(aliases));

                foreach (var (newName, sourceName) in aliases.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    ValidateName(newName);
                    ValidateName(sourceName);
                    if (!original.Names.TryGetValue(sourceName, out ushort sourceIndex))
                        throw new ArgumentException($"Source export '{sourceName}' is absent.", nameof(aliases));
                    ushort newIndex = checked((ushort)functions.Count);
                    if (!names.TryAdd(newName, newIndex))
                        throw new ArgumentException($"Export '{newName}' already exists.", nameof(aliases));
                    aliasOrdinals.Add(newName, checked((ushort)(original.OrdinalBase + newIndex)));
                    functions.Add(replacementRvas.GetValueOrDefault(newName, original.Functions[sourceIndex]));
                }

                int size = checked(DirectoryLength + functions.Count * sizeof(uint) + names.Count *
                    (sizeof(uint) + sizeof(ushort)) + original.LibraryName.Length + 1);
                foreach (string name in names.Keys)
                    size = checked(size + name.Length + 1);

                allocated = AllocateForRvas((ulong)module, original.ImageSize, checked((uint)size));
                uint replacementRva = checked((uint)((ulong)allocated - (ulong)module));
                if (replacementRvas.Values.Any(rva => InRange(rva, replacementRva, (uint)size)))
                    throw new InvalidOperationException("A replacement target overlaps the new export directory.");
                WriteReplacement(new Span<byte>((void*)allocated, size), replacementRva, original, names, functions);
                if (!VirtualProtect(allocated, (nuint)size, PageReadOnly, out _))
                    throw NativeFailure(nameof(VirtualProtect));

                long replacementPair = PackDirectory(replacementRva, (uint)size);
                installation = new ExportAliases(retainedModule, allocated, original.Slot,
                    original.DirectoryPair, replacementPair, aliasOrdinals);
                Active.Add(module, installation);
                ReplaceDirectory(original.Slot, original.DirectoryPair, replacementPair);
                installation.published = true;
                return installation;
            }
            catch (Exception installError)
            {
                // Keep the module reference and allocation alive if the directory still points at
                // them, even if an external header writer prevented rollback.
                if (installation is not null && installation.DirectoryReferencesAllocation())
                {
                    throw new InvalidOperationException(
                        "The alias directory is still referenced after a failed install. Its memory was retained.",
                        installError);
                }

                Active.Remove(module);
                var errors = new List<Exception> { installError };
                if (allocated != 0 && !VirtualFree(allocated, 0, MemRelease))
                    errors.Add(NativeFailure(nameof(VirtualFree)));
                if (!FreeLibrary(retainedModule))
                    errors.Add(NativeFailure(nameof(FreeLibrary)));
                if (errors.Count > 1)
                    throw new AggregateException(errors);
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (Sync)
        {
            if (module == 0)
                return;
            if (published)
            {
                ReplaceDirectory(slot, replacementDirectory, originalDirectory);
                published = false;
            }
            if (allocation != 0)
            {
                if (!VirtualFree(allocation, 0, MemRelease))
                    throw NativeFailure(nameof(VirtualFree));
                allocation = 0;
            }
            if (!FreeLibrary(module))
                throw NativeFailure(nameof(FreeLibrary));
            Active.Remove(module);
            module = 0;
        }
    }

    private bool DirectoryReferencesAllocation()
    {
        uint currentRva = unchecked((uint)Volatile.Read(ref *(long*)slot));
        uint replacementRva = unchecked((uint)replacementDirectory);
        uint replacementSize = unchecked((uint)(replacementDirectory >> 32));
        return InRange(currentRva, replacementRva, replacementSize);
    }

    private static Dictionary<string, uint> ValidateReplacements(nint module, OriginalExports original,
        IReadOnlyDictionary<string, string> aliases, IReadOnlyDictionary<string, nint>? targets)
    {
        var rvas = new Dictionary<string, uint>(StringComparer.Ordinal);
        if (targets is null || targets.Count == 0)
            return rvas;

        var exactAliases = new HashSet<string>(aliases.Keys, StringComparer.Ordinal);
        uint originalRva = unchecked((uint)original.DirectoryPair);
        uint originalSize = unchecked((uint)(original.DirectoryPair >> 32));
        foreach (var (alias, target) in targets)
        {
            if (!exactAliases.Contains(alias))
                throw new ArgumentException($"Replacement target '{alias}' has no matching alias.", nameof(targets));
            if (target <= module || (ulong)target - (ulong)module > uint.MaxValue)
                throw new ArgumentException($"Replacement target '{alias}' is outside the module's RVA range.", nameof(targets));
            uint rva = checked((uint)((ulong)target - (ulong)module));
            if (InRange(rva, originalRva, originalSize))
                throw new ArgumentException($"Replacement target '{alias}' overlaps the original export directory.", nameof(targets));

            MemoryInfo memory = Query((ulong)target);
            uint access = memory.Protect & 0xff;
            if (memory.State != MemCommit || (memory.Protect & PageGuard) != 0 ||
                access is not (PageExecute or PageExecuteRead or PageExecuteReadWrite or PageExecuteWriteCopy))
                throw new ArgumentException($"Replacement target '{alias}' is not in committed executable memory.", nameof(targets));
            if (!rvas.TryAdd(alias, rva))
                throw new ArgumentException($"Replacement target '{alias}' is duplicated.", nameof(targets));
        }
        return rvas;
    }

    private static bool InRange(uint rva, uint start, uint size) => rva >= start && rva < (ulong)start + size;

    private static OriginalExports ReadOriginal(nint module)
    {
        if (!K32GetModuleInformation(GetCurrentProcess(), module, out ModuleInfo moduleInfo,
            (uint)sizeof(ModuleInfo)))
            throw NativeFailure(nameof(K32GetModuleInformation));
        if (moduleInfo.BaseAddress != module || moduleInfo.SizeOfImage < 64)
            throw InvalidImage("The loaded image bounds are invalid.");

        var image = new LoadedImage((ulong)module, moduleInfo.SizeOfImage);
        ReadOnlySpan<byte> dos = image.Read(0, 64);
        if (ReadUInt16(dos, 0) != 0x5a4d)
            throw InvalidImage("The MZ signature is missing.");
        uint peOffset = ReadUInt32(dos, 60);
        if (peOffset < 64)
            throw InvalidImage("The PE header overlaps the DOS header.");
        ReadOnlySpan<byte> coff = image.Read(peOffset, CoffHeaderLength);
        if (ReadUInt32(coff, 0) != 0x00004550 || ReadUInt16(coff, 4) != Amd64 ||
            (ReadUInt16(coff, 22) & Dll) == 0)
            throw InvalidImage("The image is not an AMD64 DLL.");
        ushort sectionCount = ReadUInt16(coff, 6);
        ushort optionalSize = ReadUInt16(coff, 20);
        uint optionalRva = checked(peOffset + CoffHeaderLength);
        if (optionalSize < Pe64DataDirectoriesOffset + 8)
            throw InvalidImage("The PE optional header lacks an export directory entry.");
        ReadOnlySpan<byte> optional = image.Read(optionalRva, optionalSize);
        uint directoryCount = ReadUInt32(optional, 108);
        uint sizeOfHeaders = ReadUInt32(optional, 60);
        uint sectionTableRva = checked(optionalRva + optionalSize);
        int sectionTableSize = sectionCount * SectionHeaderLength;
        if (ReadUInt16(optional, 0) != 0x020b || ReadUInt32(optional, 56) != image.Size ||
            sizeOfHeaders > image.Size || sectionCount is 0 or > 96 ||
            (ulong)sectionTableRva + (uint)sectionTableSize > sizeOfHeaders ||
            directoryCount == 0 || directoryCount > (optionalSize - Pe64DataDirectoriesOffset) / 8)
            throw InvalidImage("The PE32+ optional header has inconsistent bounds.");
        image.Read(sectionTableRva, sectionTableSize);

        uint slotRva = checked(optionalRva + Pe64DataDirectoriesOffset);
        nint slot = checked((nint)(image.BaseAddress + slotRva));
        if ((slotRva & 7) != 0)
            throw InvalidImage("The export data directory entry is not aligned.");
        long directoryPair = Volatile.Read(ref *(long*)slot);
        uint exportRva = unchecked((uint)directoryPair);
        uint exportSize = unchecked((uint)(directoryPair >> 32));
        if (exportRva == 0 || exportSize < DirectoryLength)
            throw InvalidImage("The original export directory is absent.");
        image.ValidateRange(exportRva, exportSize);
        byte[] header = image.Read(exportRva, DirectoryLength).ToArray();
        if (ReadUInt32(header, 0) != 0)
            throw InvalidImage("The export directory uses nonzero reserved flags.");

        uint ordinalBase = ReadUInt32(header, 16);
        uint functionCount = ReadUInt32(header, 20);
        uint nameCount = ReadUInt32(header, 24);
        if (ordinalBase == 0 || functionCount == 0 ||
            (ulong)ordinalBase + functionCount - 1 > ushort.MaxValue || nameCount == 0)
            throw InvalidImage("The original export ordinal or name counts are unsupported.");

        ReadOnlySpan<byte> functionTable = image.ReadTable(ReadUInt32(header, 28), functionCount, sizeof(uint));
        ReadOnlySpan<byte> nameTable = image.ReadTable(ReadUInt32(header, 32), nameCount, sizeof(uint));
        ReadOnlySpan<byte> ordinalTable = image.ReadTable(ReadUInt32(header, 36), nameCount, sizeof(ushort));
        var functions = new uint[functionCount];
        for (int index = 0; index < functions.Length; index++)
        {
            uint entry = ReadUInt32(functionTable, index * sizeof(uint));
            if (entry != 0)
            {
                if (InRange(entry, exportRva, exportSize))
                    throw new NotSupportedException("The original export table contains a forwarder.");
                image.ValidateExportTarget(entry);
            }
            functions[index] = entry;
        }

        string libraryName = image.ReadAscii(ReadUInt32(header, 12));
        var names = new SortedDictionary<string, ushort>(StringComparer.Ordinal);
        string? priorName = null;
        for (int index = 0; index < nameCount; index++)
        {
            ushort entry = ReadUInt16(ordinalTable, index * sizeof(ushort));
            if (entry >= functionCount || functions[entry] == 0)
                throw InvalidImage("An export name maps to an out-of-bounds or empty function entry.");
            string name = image.ReadAscii(ReadUInt32(nameTable, index * sizeof(uint)));
            if (priorName is not null && StringComparer.Ordinal.Compare(priorName, name) >= 0)
                throw InvalidImage("The original export names are duplicated or out of order.");
            names.Add(name, entry);
            priorName = name;
        }

        return new OriginalExports(image.Size, slot, directoryPair, header, libraryName, ordinalBase, functions, names);
    }

    private static void WriteReplacement(Span<byte> buffer, uint rva, OriginalExports original,
        SortedDictionary<string, ushort> names, List<uint> functions)
    {
        int functionsOffset = DirectoryLength;
        int namesOffset = functionsOffset + functions.Count * sizeof(uint);
        int ordinalsOffset = namesOffset + names.Count * sizeof(uint);
        int stringOffset = ordinalsOffset + names.Count * sizeof(ushort);
        int libraryNameOffset = stringOffset;

        original.Header.CopyTo(buffer);
        WriteUInt32(buffer, 12, checked(rva + (uint)libraryNameOffset));
        WriteUInt32(buffer, 20, (uint)functions.Count);
        WriteUInt32(buffer, 24, (uint)names.Count);
        WriteUInt32(buffer, 28, checked(rva + (uint)functionsOffset));
        WriteUInt32(buffer, 32, checked(rva + (uint)namesOffset));
        WriteUInt32(buffer, 36, checked(rva + (uint)ordinalsOffset));
        foreach (uint function in functions)
        {
            WriteUInt32(buffer, functionsOffset, function);
            functionsOffset += sizeof(uint);
        }

        stringOffset += WriteAscii(buffer[stringOffset..], original.LibraryName);
        foreach (var (name, index) in names)
        {
            WriteUInt32(buffer, namesOffset, checked(rva + (uint)stringOffset));
            BinaryPrimitives.WriteUInt16LittleEndian(buffer[ordinalsOffset..], index);
            stringOffset += WriteAscii(buffer[stringOffset..], name);
            namesOffset += sizeof(uint);
            ordinalsOffset += sizeof(ushort);
        }
    }

    private static int WriteAscii(Span<byte> buffer, string text)
    {
        int length = Encoding.ASCII.GetBytes(text, buffer);
        buffer[length] = 0;
        return length + 1;
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.AsSpan().ContainsAnyExceptInRange('\x01', '\x7f'))
            throw new ArgumentException("Export names must be nonempty ASCII without a NUL character.");
    }

    private static nint AllocateForRvas(ulong moduleBase, uint imageSize, uint size)
    {
        GetSystemInfo(out SystemInfo info);
        ulong position = AlignUp(moduleBase + imageSize, info.AllocationGranularity);
        ulong limit = Math.Min(checked(moduleBase + uint.MaxValue), checked((ulong)info.MaximumAddress + 1));
        ulong pageSize = AlignUp(size, info.PageSize);
        while (position < limit && pageSize <= limit - position)
        {
            MemoryInfo region = Query(position);
            ulong end = checked((ulong)region.BaseAddress + (ulong)region.RegionSize);
            if (end <= position)
                throw new InvalidOperationException("VirtualQuery returned an invalid memory region.");
            if (region.State == MemFree)
            {
                ulong candidate = AlignUp(Math.Max(position, (ulong)region.BaseAddress), info.AllocationGranularity);
                ulong upperBound = Math.Min(end, limit);
                while (candidate < upperBound && pageSize <= upperBound - candidate)
                {
                    nint result = VirtualAlloc(checked((nint)candidate), (nuint)pageSize, MemReserve | MemCommit, PageReadWrite);
                    if (result != 0)
                        return result;
                    if (Marshal.GetLastPInvokeError() != InvalidAddress)
                        throw NativeFailure(nameof(VirtualAlloc));
                    candidate += info.AllocationGranularity;
                }
            }
            position = AlignUp(end, info.AllocationGranularity);
        }
        throw new InvalidOperationException("No virtual memory for the replacement fits the module's 32-bit RVA range.");
    }

    private static ulong AlignUp(ulong value, uint alignment) =>
        checked((value + alignment - 1) / alignment * alignment);

    private static void ReplaceDirectory(nint slot, long expected, long replacement)
    {
        uint protection = Query((ulong)slot).Protect;
        if (protection != PageReadOnly && protection != PageReadWrite && protection != PageWriteCopy)
            throw InvalidImage("The export data directory is not on a non-executable readable header page.");
        if (!VirtualProtect(slot, sizeof(long), PageReadWrite, out uint previousProtection))
            throw NativeFailure(nameof(VirtualProtect));

        ref long value = ref *(long*)slot;
        long observed = Interlocked.CompareExchange(ref value, replacement, expected);
        if (!VirtualProtect(slot, sizeof(long), previousProtection, out _))
        {
            Exception error = NativeFailure(nameof(VirtualProtect));
            if (observed == expected)
                Interlocked.CompareExchange(ref value, expected, replacement);
            if (!VirtualProtect(slot, sizeof(long), previousProtection, out _))
                throw new AggregateException("Failed to restore export header page protection.", error,
                    NativeFailure(nameof(VirtualProtect)));
            throw error;
        }
        if (observed != expected)
            throw new InvalidOperationException("The module's export data directory was changed externally.");
    }

    private static long PackDirectory(uint rva, uint size) => unchecked((long)(((ulong)size << 32) | rva));

    private static uint ReadUInt32(ReadOnlySpan<byte> buffer, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buffer[offset..]);

    private static ushort ReadUInt16(ReadOnlySpan<byte> buffer, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(buffer[offset..]);

    private static void WriteUInt32(Span<byte> buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[offset..], value);

    private static BadImageFormatException InvalidImage(string message) => new(message);

    private static Win32Exception NativeFailure(string operation)
    {
        int code = Marshal.GetLastPInvokeError();
        return new Win32Exception(code, $"{operation} failed (Win32 code {code}).");
    }

    private static MemoryInfo Query(ulong address)
    {
        if (VirtualQuery(checked((nint)address), out MemoryInfo info, (nuint)sizeof(MemoryInfo)) != (nuint)sizeof(MemoryInfo))
            throw NativeFailure(nameof(VirtualQuery));
        return info;
    }

    private sealed record OriginalExports(uint ImageSize, nint Slot, long DirectoryPair, byte[] Header,
        string LibraryName, uint OrdinalBase, uint[] Functions, SortedDictionary<string, ushort> Names);

    private readonly record struct LoadedImage(ulong BaseAddress, uint Size)
    {
        public void ValidateRange(uint rva, uint length)
        {
            if ((ulong)rva + length > Size)
                throw InvalidImage("An export RVA points outside the original image.");
        }

        public ReadOnlySpan<byte> Read(uint rva, int length)
        {
            ValidateRange(rva, checked((uint)length));
            ulong start = checked(BaseAddress + rva);
            ulong end = start + (uint)length;
            for (ulong position = start; position < end;)
                position = ReadableRegionEnd(position);
            return new ReadOnlySpan<byte>((void*)start, length);
        }

        public ReadOnlySpan<byte> ReadTable(uint rva, uint count, uint elementSize)
        {
            ulong bytes = (ulong)count * elementSize;
            if (rva == 0 || rva % elementSize != 0 || bytes > int.MaxValue)
                throw InvalidImage("An export metadata table exceeds supported bounds.");
            return Read(rva, (int)bytes);
        }

        public void ValidateExportTarget(uint rva)
        {
            ValidateRange(rva, 1);
            ulong position = checked(BaseAddress + rva);
            MemoryInfo memory = CommittedImageRegion(position);
            uint access = memory.Protect & 0xff;
            if (!IsReadable(access) && access != PageExecute)
                throw InvalidImage("An export target is neither readable nor executable.");
        }

        public string ReadAscii(uint rva)
        {
            if (rva == 0)
                throw InvalidImage("The image contains a null export name RVA.");
            ValidateRange(rva, 1);
            ulong start = checked(BaseAddress + rva);
            ulong imageEnd = checked(BaseAddress + Size);
            for (ulong position = start; position < imageEnd;)
            {
                ulong end = Math.Min(ReadableRegionEnd(position), imageEnd);
                var region = new ReadOnlySpan<byte>((void*)position, checked((int)(end - position)));
                int terminator = region.IndexOf((byte)0);
                ReadOnlySpan<byte> characters = terminator < 0 ? region : region[..terminator];
                if (characters.ContainsAnyInRange((byte)128, byte.MaxValue))
                    throw InvalidImage("An export name contains a non-ASCII character.");
                if (terminator >= 0)
                {
                    int length = checked((int)(position - start) + terminator);
                    if (length == 0)
                        throw InvalidImage("An export name is empty.");
                    return Encoding.ASCII.GetString(new ReadOnlySpan<byte>((void*)start, length));
                }
                position = end;
            }
            throw InvalidImage("An export name is not terminated within the original image.");
        }

        private ulong ReadableRegionEnd(ulong position)
        {
            MemoryInfo memory = CommittedImageRegion(position);
            if (!IsReadable(memory.Protect & 0xff))
                throw InvalidImage("Export metadata points into unreadable image memory.");
            return checked((ulong)memory.BaseAddress + (ulong)memory.RegionSize);
        }

        private MemoryInfo CommittedImageRegion(ulong position)
        {
            MemoryInfo memory = Query(position);
            ulong end = checked((ulong)memory.BaseAddress + (ulong)memory.RegionSize);
            if ((ulong)memory.AllocationBase != BaseAddress || memory.Type != MemImage ||
                memory.State != MemCommit || (memory.Protect & PageGuard) != 0 ||
                (ulong)memory.BaseAddress > position || end <= position)
                throw InvalidImage("An export RVA points outside committed image memory.");
            return memory;
        }

        private static bool IsReadable(uint access) => access is PageReadOnly or PageReadWrite or PageWriteCopy or
            PageExecuteRead or PageExecuteReadWrite or PageExecuteWriteCopy;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct ModuleInfo
    {
        public nint BaseAddress;
        public uint SizeOfImage;
        public nint EntryPoint;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleExW(uint flags, nint address, out nint module);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetModuleInformation(nint process, nint module, out ModuleInfo info, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint module);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void GetSystemInfo(out SystemInfo info);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nuint VirtualQuery(nint address, out MemoryInfo info, nuint length);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint VirtualAlloc(nint address, nuint size, uint flags, uint protection);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualProtect(nint address, nuint size, uint protection, out uint oldProtection);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(nint address, nuint size, uint flags);
}
