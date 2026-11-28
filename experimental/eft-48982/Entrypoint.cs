using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SPTushonka.NativeCompatibility;
using SPTushonka.PrePatch.Loader;

namespace Doorstop;

public static class Entrypoint
{
    internal static readonly string GameRoot = Path.GetDirectoryName(Environment.ProcessPath)
        ?? throw new InvalidOperationException("Cannot locate the game executable");
    private static ExportAliases? aliases;
    private static readonly List<IDisposable> Adapters = [];
    private static readonly Dictionary<string,object?> Report = new() { ["prototype"]=true,["gameplayVerified"]=false };
    private static readonly string ReportPath=Path.Combine(GameRoot,"BepInEx","compatibility-bootstrap-report.json");

    public static void Start()
    {
        try
        {
            if(!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException();
            var process=Process.GetCurrentProcess();
            var configPath=Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!,"compatibility-bootstrap-config.json");
            using var config=JsonDocument.Parse(File.ReadAllText(configPath));
            if(!config.RootElement.TryGetProperty("enableExperimental48982",out var enabled) || !enabled.GetBoolean())
                throw new InvalidOperationException("Experimental EFT 48982 compatibility was not explicitly enabled");
            var mode=config.RootElement.GetProperty("mode").GetString();
            if(mode is not ("probe" or "preloader")) throw new InvalidOperationException("Unknown diagnostic mode");
            if(!string.Equals(Path.GetFileName(Environment.ProcessPath),"EscapeFromTarkov.exe",StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(Path.Combine(GameRoot,"SPT_Runtime")))
                throw new InvalidOperationException("This bootstrap requires a separate SPT game installation");
            var ga=process.Modules.Cast<ProcessModule>().Single(m=>m.ModuleName.Equals("GameAssembly.dll",StringComparison.OrdinalIgnoreCase));
            if(!string.Equals(ga.FileName,Path.Combine(GameRoot,"GameAssembly.dll"),StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected native module path");
            var profile=CompatibilityProfile.Root;
            if(HashFile(ga.FileName)!=profile.GetProperty("gameAssemblySha256").GetString()
                || HashFile(Path.Combine(GameRoot,"UnityPlayer.dll"))!=profile.GetProperty("unityPlayerSha256").GetString())
                throw new InvalidOperationException("Unsupported game or Unity build; no aliases installed");
            // Only the export directory is read from the encrypted file. Runtime
            // code must already be initialized, and is verified against hashes.
            var pe=new PeView(File.ReadAllBytes(ga.FileName));
            var exports=pe.Exports.ToDictionary(e=>e.Ordinal+1);
            var plans=profile.GetProperty("plans").EnumerateArray().ToDictionary(p=>p.GetProperty("peOrdinal").GetInt32());
            var names=new Dictionary<string,string>(StringComparer.Ordinal);
            var replacements=new Dictionary<string,nint>(StringComparer.Ordinal);
            foreach(var row in profile.GetProperty("aliases").EnumerateArray())
            {
                var name=row.GetProperty("canonicalName").GetString()!;
                var ordinal=row.GetProperty("peOrdinal").GetInt32();
                var original=exports[ordinal];
                if(NativeLibrary.GetExport(ga.BaseAddress,original.Name)!=ga.BaseAddress+original.Rva) throw new InvalidOperationException("Original export changed: "+name);
                names.Add(name,original.Name);
                if(plans.TryGetValue(ordinal,out var plan))
                {
                    Report["buildingAdapter"]=name;
                    var rva=plan.GetProperty("wrapperRva").GetInt32();
                    var actual=new byte[0x200];
                    Marshal.Copy(ga.BaseAddress+rva,actual,0,actual.Length);
                    if(Convert.ToHexStringLower(SHA256.HashData(actual))!=plan.GetProperty("wrapperSha256").GetString())
                        throw new InvalidOperationException("Runtime wrapper changed or is not initialized: "+name);
                    var adapter=AdapterFactory.Build(ga.BaseAddress,plan);
                    Adapters.Add(adapter.Lease);
                    replacements.Add(name,adapter.Entry);
                }
                else if(name=="il2cpp_resolve_icall")
                {
                    var icalls=ICallAliases.Create(ga.BaseAddress,ga.BaseAddress+original.Rva);
                    Adapters.Add(icalls);
                    replacements.Add(name,icalls.EntryPoint);
                }
                else if(name=="il2cpp_runtime_invoke")
                {
                    // Chainloader detours the real body, not a five-byte jump that
                    // shares its following bytes with another export.
                    var thunk=new byte[5];
                    Marshal.Copy(ga.BaseAddress+original.Rva,thunk,0,thunk.Length);
                    if(thunk[0]!=0xE9) throw new InvalidOperationException("Unexpected invoke thunk");
                    int body=checked(original.Rva+5+BitConverter.ToInt32(thunk,1));
                    if(!pe.IsExecutable(body) || body!=0x5e3d60) throw new InvalidOperationException("Invoke target changed");
                    replacements.Add(name,ga.BaseAddress+body);
                }
            }
            if(names.Count!=235 || Adapters.Count!=39) throw new InvalidOperationException($"Incomplete adapter inventory {names.Count}/{Adapters.Count}");
            // This Unity build has no mono_class_setup_vtable export. Interop's
            // last fallback (class_has_references) initializes fields only.
            // The actual Class::Init is independently reached from object_new:
            // 661c30 -> 5f1600 -> 5db4f0, and tests initialized at klass+0x135.
            var classInitBytes=new byte[64];
            Marshal.Copy(ga.BaseAddress+0x5db4f0,classInitBytes,0,classInitBytes.Length);
            if(Convert.ToHexStringLower(SHA256.HashData(classInitBytes))!="02038bac52e9c9901727778f430b7703685219c5df6630a470bbff4c91bfdd35")
                throw new InvalidOperationException("Class::Init implementation changed");
            names.Add("mono_class_setup_vtable",names["il2cpp_class_has_references"]);
            replacements.Add("mono_class_setup_vtable",ga.BaseAddress+0x5db4f0);
            Report["classInitRva"]="0x5db4f0";
            aliases=ExportAliases.Install(ga.BaseAddress,names,replacements);
            Report.Remove("buildingAdapter");
            Report["aliases"]=names.Count;
            Report["adapters"]=Adapters.Count;
            Report["originalExportsPreserved"]=exports.Values.All(e=>NativeLibrary.GetExport(ga.BaseAddress,e.Name)==ga.BaseAddress+e.Rva);
            ProbeApi(ga.BaseAddress);
            Report["nativeApiProbePassed"]=true;
            Save();
            if(mode=="probe") return;
            AppContext.SetSwitch("SPTushonka.Experimental.Eft48982",true);
            var entry=Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!,"BepInEx.Unity.IL2CPP.dll"))
                .GetType("Doorstop.Entrypoint",true)!.GetMethod("Start",BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)!;
            Report["enteringPreloader"]=true; Save();
            entry.Invoke(null,null);
            Report["preloaderReturned"]=true; Save();
        }
        catch(Exception error)
        {
            Report["error"]=error.ToString();
            try { Save(); } catch(IOException) { } catch(UnauthorizedAccessException) { }
            // Never continue into BepInXDX with a partially initialized native API.
            Environment.Exit(2);
        }
    }

    private static void ProbeApi(nint module)
    {
        T Fn<T>(string name) where T:Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module,name));
        var domain=Fn<GetPointer>("il2cpp_domain_get")();
        if(domain==0) throw new InvalidOperationException("No IL2CPP domain");
        var list=Fn<GetAssemblies>("il2cpp_domain_get_assemblies")(domain,out nuint count);
        if(list==0 || count<140 || count>180) throw new InvalidOperationException("Unexpected domain assembly count");
        nint coreImage=0;
        var imageOf=Fn<GetFromPointer>("il2cpp_assembly_get_image");
        var nameOfImage=Fn<GetFromPointer>("il2cpp_image_get_name");
        for(int i=0;i<(int)count;i++)
        {
            var image=imageOf(Marshal.ReadIntPtr(list,i*IntPtr.Size));
            if(ReadName(nameOfImage(image))=="mscorlib.dll") coreImage=image;
        }
        if(coreImage==0) throw new InvalidOperationException("mscorlib image not found");
        var type=Fn<FindClass>("il2cpp_class_from_name")(coreImage,"System","Type");
        if(type==0 || ReadName(Fn<GetFromPointer>("il2cpp_class_get_name")(type))!="Type") throw new InvalidOperationException("System.Type lookup mismatch");
        var method=Fn<FindMethod>("il2cpp_class_get_method_from_name")(type,"op_Equality",2);
        if(method==0 || ReadName(Fn<GetFromPointer>("il2cpp_method_get_name")(method))!="op_Equality") throw new InvalidOperationException("Equality method lookup mismatch");
        uint token=Fn<GetToken>("il2cpp_method_get_token")(method);
        if(token!=0x06000c01) throw new InvalidOperationException("Current build method token mismatch");
        Report["domainAssemblyCount"]=(ulong)count;
        Report["typeEqualityToken"]=token;
        Report["probeMethod"]="System.Type.op_Equality(Type,Type)";
    }

    private static string ReadName(nint pointer)
    {
        if(pointer==0) throw new InvalidOperationException("Null native name");
        var data=new List<byte>();
        for(int i=0;i<256;i++)
        {
            byte b=Marshal.ReadByte(pointer,i);
            if(b==0) return System.Text.Encoding.UTF8.GetString(data.ToArray());
            data.Add(b);
        }
        throw new InvalidOperationException("Native name exceeded diagnostic bound");
    }
    private static string HashFile(string path) { using var file=File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(file)); }
    private static void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ReportPath)!);
        File.WriteAllText(ReportPath,JsonSerializer.Serialize(Report,new JsonSerializerOptions{WriteIndented=true}));
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint GetPointer();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint GetFromPointer(nint input);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint GetAssemblies(nint domain,out nuint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl,CharSet=CharSet.Ansi)] private delegate nint FindClass(nint image,string ns,string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl,CharSet=CharSet.Ansi)] private delegate nint FindMethod(nint type,string name,int argumentCount);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GetToken(nint method);
}
