using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

// Diagnostic-only static AssemblyRef closure over explicitly pinned bytes. This does not model CLR load contexts.
internal static class Program
{
    const int Refused = 2;
    const long MaxFile = 64 * 1024 * 1024, MaxTotal = 512 * 1024 * 1024;
    static int Main(string[] a)
    {
        string? stage = null;
        try
        {
            if (a.Length != 4 || a[0] != "capture-v1") throw new InvalidDataException("Usage: capture-v1 <input.json> <input-sha256> <new-output-dir>");
            string manifestPath = Path.GetFullPath(a[1]), output = Path.GetFullPath(a[3]);
            if (Directory.Exists(output) || File.Exists(output)) throw new InvalidDataException("Output must be new.");
            byte[] raw = Read(manifestPath, 2 * 1024 * 1024);
            if (Hash(raw) != a[2]) throw new InvalidDataException("Input manifest SHA-256 mismatch.");
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 24 }); Dup(doc.RootElement);
            var root = doc.RootElement;
            Exact(root, "schema", "assemblies", "roots");
            if (S(root,"schema") != "hybridcpu.generator-dependency-closure-input/v1") throw new InvalidDataException("Unsupported schema.");
            var pins = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var e in root.GetProperty("assemblies").EnumerateArray())
            {
                Exact(e,"id","path","byteLength","sha256"); string id=S(e,"id");
                if (!System.Text.RegularExpressions.Regex.IsMatch(id,"^[A-Za-z0-9._-]{1,128}$") || pins.ContainsKey(id)) throw new InvalidDataException("Invalid or duplicate image id.");
                long len=e.GetProperty("byteLength").GetInt64(); byte[] b=Read(S(e,"path"), MaxFile);
                if(len!=b.LongLength || Hash(b)!=S(e,"sha256")) throw new InvalidDataException("Pinned image bytes mismatch: "+id);
                total=checked(total+b.LongLength); if(total>MaxTotal) throw new InvalidDataException("Total input limit exceeded.");
                using var pe = new PEReader(new MemoryStream(b, writable:false)); if(!pe.HasMetadata) throw new InvalidDataException("Input is not a managed PE image: "+id);
                var md=pe.GetMetadataReader(); var def=md.GetAssemblyDefinition();
                pins.Add(id,new Image(id,b,Identity(def.Name.IsNil?"":md.GetString(def.Name),def.Version,def.Culture.IsNil?"neutral":md.GetString(def.Culture),def.PublicKey.IsNil?Array.Empty<byte>():md.GetBlobBytes(def.PublicKey),true), References(md)));
            }
            var roots=root.GetProperty("roots").EnumerateArray().Select(x=>x.GetString()??"").ToArray();
            if(roots.Length==0 || roots.Distinct(StringComparer.Ordinal).Count()!=roots.Length || roots.Any(x=>!pins.ContainsKey(x))) throw new InvalidDataException("Roots must uniquely identify supplied pinned images.");
            var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase); var edges=new List<object>(); var queue=new Queue<string>(roots);
            while(queue.Count>0)
            {
                string id=queue.Dequeue(); if(!visited.Add(id)) continue; var image=pins[id];
                foreach(var wanted in image.Refs)
                {
                    var matches=pins.Values.Where(x=>x.Identity.Equals(wanted,StringComparison.OrdinalIgnoreCase)).ToArray();
                    if(matches.Length!=1) throw new InvalidDataException($"AssemblyRef {wanted} from {id} resolved to {matches.Length} supplied pinned images; closure refused.");
                    edges.Add(new { from=id, reference=wanted, to=matches[0].Id }); queue.Enqueue(matches[0].Id);
                }
            }
            string parent=Path.GetDirectoryName(output)!; if(!Directory.Exists(parent)) throw new InvalidDataException("Output parent must exist.");
            stage=output+".staging-"+Guid.NewGuid().ToString("N"); Directory.CreateDirectory(stage);
            var rows=new List<object>(); int i=0;
            foreach(string id in visited.OrderBy(x=>x,StringComparer.OrdinalIgnoreCase)) { var im=pins[id]; string name=$"image-{i++:D4}.dll"; File.WriteAllBytes(Path.Combine(stage,name),im.Bytes); rows.Add(new { id, artifact=name, byteLength=im.Bytes.LongLength, sha256=Hash(im.Bytes), assemblyIdentity=im.Identity }); }
            var receipt=new { schema="hybridcpu.hardwarebridge.generator-dependency-closure/v1", qualification="DiagnosticOnly", status="StaticAssemblyRefClosureCaptured", inputManifestSha256=Hash(raw), roots, images=rows, edges, claims=new { runtimeResolution="NotEstablished", analyzerExecution="NotEstablished", dependencyCompleteness="StaticRefsOnly", admission="NotEstablished" } };
            File.WriteAllText(Path.Combine(stage,"closure-receipt.json"),JsonSerializer.Serialize(receipt,new JsonSerializerOptions{WriteIndented=true})); Directory.Move(stage,output); stage=null; Console.WriteLine(JsonSerializer.Serialize(receipt)); return 0;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException or BadImageFormatException or OverflowException or InvalidOperationException)
        { Console.Error.WriteLine("REFUSED: "+ex.Message); return Refused; }
        finally { if(stage is not null) try { Directory.Delete(stage,true); } catch { } }
    }
    static string[] References(MetadataReader md) => md.AssemblyReferences.Select(h=>{var a=md.GetAssemblyReference(h);return Identity(md.GetString(a.Name),a.Version,a.Culture.IsNil?"neutral":md.GetString(a.Culture),a.PublicKeyOrToken.IsNil?Array.Empty<byte>():md.GetBlobBytes(a.PublicKeyOrToken),(((int)a.Flags)&1)!=0);}).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    static string Identity(string n,Version v,string c,byte[] key,bool full) { string token="null"; if(key.Length>0){if(full){byte[] digest=SHA1.HashData(key);token=Convert.ToHexString(digest[^8..].Reverse().ToArray()).ToLowerInvariant();}else token=Convert.ToHexString(key).ToLowerInvariant();} return $"{n}, Version={v}, Culture={c}, PublicKeyToken={token}"; }
    static byte[] Read(string p,long max) { p=Path.GetFullPath(p); for(DirectoryInfo? d=Directory.Exists(p)?new(p):new FileInfo(p).Directory;d!=null;d=d.Parent) if((d.Attributes&FileAttributes.ReparsePoint)!=0) throw new InvalidDataException("Reparse path refused."); if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0) throw new InvalidDataException("Reparse file refused."); using var f=new FileStream(p,FileMode.Open,FileAccess.Read,FileShare.Read); if(f.Length>max) throw new InvalidDataException("Input size limit exceeded."); using var m=new MemoryStream(); f.CopyTo(m); return m.ToArray(); }
    static string Hash(byte[] b)=>Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant(); static string S(JsonElement e,string n)=>e.GetProperty(n).GetString()??throw new InvalidDataException("Null string: "+n);
    static void Exact(JsonElement e,params string[] names){var got=e.EnumerateObject().Select(x=>x.Name).ToArray();if(got.Length!=names.Length||got.Except(names).Any()||names.Except(got).Any())throw new InvalidDataException("Unknown or missing JSON fields.");}
    static void Dup(JsonElement e){if(e.ValueKind==JsonValueKind.Object){var n=e.EnumerateObject().Select(x=>x.Name).ToArray();if(n.Distinct(StringComparer.Ordinal).Count()!=n.Length)throw new InvalidDataException("Duplicate JSON property.");foreach(var x in e.EnumerateObject())Dup(x.Value);}else if(e.ValueKind==JsonValueKind.Array)foreach(var x in e.EnumerateArray())Dup(x);}
    record Image(string Id,byte[] Bytes,string Identity,string[] Refs);
}
