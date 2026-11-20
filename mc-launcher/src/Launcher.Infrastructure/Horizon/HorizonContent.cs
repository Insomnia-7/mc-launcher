using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Application.Experience;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Tomlyn;
using Tomlyn.Model;

namespace Launcher.Infrastructure.Horizon;

public sealed record HorizonContentIndex(int Schema,HorizonProject[] Projects,HorizonRevocation[] Revoked);
public sealed record HorizonRevocation(string Id,string? Sha256,string Reason);
public sealed record HorizonProject(string Id,string Kind,string Name,string Summary,string Description,string Source,string? Key,string[] Categories,HorizonRelease[] Versions)
{
    public string SignatureText=>string.IsNullOrEmpty(Key)?"作者未签名 · 校验 SHA-256":"校验作者签名及 SHA-256";
}
public sealed record HorizonRelease(string Version,string Api,string Game,string? Published,HorizonPackage File,HorizonRequirement[]? Requires,string? Side=null,string[]? Capabilities=null);
public sealed record HorizonRequirement(string Id,string Version,string Sha256);
public sealed record HorizonPackage(string Name,string Url,long Size,string Sha256,string? Signature);
public sealed record HorizonInstalledContent(string Id,string Name,string Kind,string Version,string Sha256,string[] Files,bool Enabled=true);

/// <summary>The official Horizon registry, isolated from Java providers and game directories.</summary>
public sealed class HorizonContent(HttpClient http)
{
    public const string IndexUrl="https://horizon-rust.github.io/horizon-mods/index.json";
    private static readonly JsonSerializerOptions Json=new(){PropertyNameCaseInsensitive=true};
    public async Task<HorizonContentIndex> LoadAsync(CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(20));ct=timeout.Token;
        using var input=await http.GetStreamAsync(IndexUrl,ct).ConfigureAwait(false);
        var index=await JsonSerializer.DeserializeAsync<HorizonContentIndex>(input,Json,ct).ConfigureAwait(false)??throw new InvalidDataException("Rust 资源索引为空。");
        if(index.Schema!=1||index.Projects is null||index.Revoked is null)throw new InvalidDataException("暂不支持此 Rust 资源索引格式。");
        if(index.Projects.GroupBy(p=>p.Id).Any(g=>g.Count()>1))throw new InvalidDataException("Rust 资源索引存在重复标识。");
        return index;
    }
    public static string Compatibility(HorizonProject project,HorizonRelease release,HorizonContentIndex index,JsonElement content,string minecraft)
    {
        if(index.Revoked.Any(r=>r.Id==project.Id&&(r.Sha256 is null||r.Sha256.Equals(release.File.Sha256,StringComparison.OrdinalIgnoreCase))))return "此文件已被上游撤回";
        if(release.Game!=minecraft)return "需要 MC "+release.Game;
        if(content.ValueKind!=JsonValueKind.Object)return "此构建未声明资源兼容接口，请更新构建";
        if(!content.TryGetProperty("index",out var supported)||!supported.TryGetProperty("schema",out var schema)||schema.GetInt32()<index.Schema)return "此构建不支持当前资源索引格式";
        if(project.Kind is "native-mod")return "此原生模组需要重建 Horizon，当前不支持直接安装";
        bool Api(string kind)=>content.TryGetProperty(kind,out var node)&&node.TryGetProperty("api",out var apis)&&apis.EnumerateArray().Any(a=>a.GetString()==release.Api);
        bool Format(string kind)=>content.TryGetProperty(kind,out var node)&&node.TryGetProperty("format",out var format)&&(format.ValueKind==JsonValueKind.Array?format[0].ToString():format.ToString())==release.Api.Split('.')[0];
        return project.Kind switch
        {
            "mod"=>Api("mod")?"":"模组 API 不兼容："+release.Api,
            "shader"=>Api("shader")&&content.GetProperty("shader").GetProperty("schema").GetInt32()==1?"":"光影 API 不兼容："+release.Api,
            "shaderpack"=>content.TryGetProperty("shader",out _)?"":"此构建未声明光影支持",
            "modpack"=>Format("modpack")?"":"整合包格式不兼容",
            "resourcepack"=>Format("resourcepack")?"":"资源包格式与此构建不匹配",
            "datapack"=>Format("datapack")?"":"数据包格式与此构建不匹配",
            _=>"暂不支持此资源类型"
        };
    }
    public static IReadOnlyList<HorizonInstalledContent> Installed(string game)=>ExperienceFiles.Read<List<HorizonInstalledContent>>(Path.Combine(game,".fangyu-content.json"))??[];
    private static (string Id,string? WorldFile) RegistrationKey(HorizonInstalledContent item)
        => (item.Id,item.Kind=="datapack"?item.Files.FirstOrDefault()?.Replace('\\','/'):null);
    private static string Safe(string value)=>Regex.IsMatch(value,"^[a-z0-9_]{1,64}$")?value:throw new InvalidDataException("Rust 资源标识无效。");
    public static bool AllowedUrl(HorizonProject project,HorizonRelease release)
    {
        var file=release.File;
        if(Path.GetFileName(file.Name)!=file.Name||file.Name.IndexOfAny(['/', '\\', ':'])>=0)return false;
        if(!Uri.TryCreate(file.Url,UriKind.Absolute,out var url)||url.Scheme!="https"||url.Host!="github.com"||url.Port!=443||url.UserInfo.Length>0||url.Query.Length>0||url.Fragment.Length>0)return false;
        if(url.AbsolutePath==$"/horizon-rust/horizon-mods/releases/download/{project.Id}-{release.Version}/{file.Name}")return true;
        if(!Uri.TryCreate(project.Source,UriKind.Absolute,out var source)||source.Scheme!="https"||source.Host!="github.com")return false;
        var parts=source.AbsolutePath.Trim('/').Split('/');
        return parts.Length==2&&url.AbsolutePath.StartsWith($"/{parts[0]}/{parts[1]}/releases/download/",StringComparison.Ordinal)&&url.Segments.Length==7&&Uri.UnescapeDataString(url.Segments[^1])==file.Name;
    }
    public static void VerifySignature(byte[] bytes,string keyText,string signatureText)
    {
        var key=Convert.FromBase64String(keyText);var lines=signatureText.Replace("\r","").Trim().Split('\n');
        if(key.Length!=42||lines.Length!=4||!lines[2].StartsWith("trusted comment: ",StringComparison.Ordinal))throw new InvalidDataException("作者签名格式无效。");
        var sig=Convert.FromBase64String(lines[1]);var global=Convert.FromBase64String(lines[3]);
        if(sig.Length!=74||global.Length!=64||!key.AsSpan(2,8).SequenceEqual(sig.AsSpan(2,8)))throw new InvalidDataException("作者签名密钥不匹配。");
        byte[] message;
        if(sig[0]==(byte)'E'&&sig[1]==(byte)'D'){var hash=new Blake2bDigest(512);hash.BlockUpdate(bytes,0,bytes.Length);message=new byte[64];hash.DoFinal(message,0);}
        else if(sig[0]==(byte)'E'&&sig[1]==(byte)'d')message=bytes;
        else throw new InvalidDataException("不支持此作者签名算法。");
        var trusted=sig.AsSpan(10,64).ToArray().Concat(Encoding.UTF8.GetBytes(lines[2][17..])).ToArray();
        if(!Ed25519.Verify(sig,10,key,10,message,0,message.Length)||!Ed25519.Verify(global,0,key,10,trusted,0,trusted.Length))throw new InvalidDataException("作者签名验证失败。");
    }
    public static void VerifyFile(HorizonProject project,HorizonRelease release,byte[] bytes)
    {
        if(release.File.Size is <=0 or >67108864||bytes.LongLength!=release.File.Size||!Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(release.File.Sha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Rust 资源大小或 SHA-256 校验失败。");
        if(!string.IsNullOrEmpty(project.Key))VerifySignature(bytes,project.Key,release.File.Signature??throw new InvalidDataException("资源缺少作者签名。"));
    }
    private static TomlTable Manifest(ZipArchive zip,string name)
    {
        var entry=zip.GetEntry(name)??throw new InvalidDataException("资源包缺少 "+name);
        if(entry.Length>1048576)throw new InvalidDataException("资源包清单过大。");
        using var reader=new StreamReader(entry.Open());return Toml.ToModel(reader.ReadToEnd());
    }
    private static string Text(TomlTable table,string name)=>table.TryGetValue(name,out var value)?value?.ToString()??"":"";
    public static void ValidatePackage(HorizonProject project,HorizonRelease release,ZipArchive zip)
    {
        if(zip.Entries.Any(e=>e.FullName.StartsWith('/')||e.FullName.Contains('\\')||e.FullName.Contains(':')||e.FullName.Split('/').Any(p=>p is ".." or ".")||(e.ExternalAttributes>>16&0xF000)==0xA000))throw new InvalidDataException("资源包包含不安全路径。");
        if(project.Kind is "mod" or "modpack" or "shader")
        {
            var table=Manifest(zip,project.Kind switch{"mod"=>"horizon-mod.toml","modpack"=>"horizon-modpack.toml",_=>"horizon-shaders.toml"});
            if(Text(table,"id")!=project.Id||Text(table,"version")!=release.Version)throw new InvalidDataException("资源包清单与索引身份不一致。");
            if(project.Kind=="mod"&&(Text(table,"api")!=release.Api||table.ContainsKey("native")))throw new InvalidDataException("模组 API 不一致或包含需要重建的原生代码。");
            if(project.Kind=="mod"&&(release.Side is not null&&Text(table,"side")!=release.Side||release.Capabilities is not null&&!(table.TryGetValue("capabilities",out var caps)&&caps is TomlArray declared&&declared.Select(x=>x?.ToString()??"").Order().SequenceEqual(release.Capabilities.Order()))))throw new InvalidDataException("模组运行端或能力声明与索引不一致。");
            if(project.Kind=="modpack"&&Text(table,"format")!=release.Api)throw new InvalidDataException("整合包格式与索引不一致。");
            if(project.Kind=="modpack"&&Text(table,"game")!=release.Game)throw new InvalidDataException("整合包游戏版本与索引不一致。");
            if(project.Kind=="shader"&&(Text(table,"api")!=release.Api||Text(table,"schema")!="1"))throw new InvalidDataException("光影格式与索引不一致。");
        }
        else if(project.Kind=="shaderpack")
        {if(!zip.Entries.Any(e=>e.FullName.StartsWith("shaders/",StringComparison.Ordinal)))throw new InvalidDataException("光影包缺少 shaders 目录。");}
        else
        {
            var entry=zip.GetEntry("pack.mcmeta")??throw new InvalidDataException("资源包缺少 pack.mcmeta。");
            if(entry.Length>1048576)throw new InvalidDataException("资源包清单过大。");
            using var json=JsonDocument.Parse(entry.Open());var pack=json.RootElement.GetProperty("pack");
            var format=pack.TryGetProperty("min_format",out var min)?(min.ValueKind==JsonValueKind.Array?min[0].ToString():min.ToString()):pack.GetProperty("pack_format").ToString();
            if(format!=release.Api.Split('.')[0])throw new InvalidDataException("资源包格式与索引不一致。");
            if(project.Kind=="datapack"&&!zip.Entries.Any(e=>e.FullName.StartsWith("data/",StringComparison.Ordinal)))throw new InvalidDataException("数据包缺少 data 目录。");
        }
    }
    private static string ContentFile(HorizonProject p,HorizonRelease r,string? world)=>p.Kind switch
    {
        "mod"=>"horizon-mods/"+Safe(p.Id)+".hmod",
        "resourcepack"=>"resourcepacks/"+Safe(p.Id)+".zip",
        "shader"=>"shaderpacks/"+Safe(p.Id)+".hshader",
        "shaderpack"=>"shaderpacks/"+Safe(p.Id)+".zip",
        "datapack" when !string.IsNullOrEmpty(world)=>"saves/"+world+"/datapacks/"+Safe(p.Id)+".zip",
        "datapack"=>throw new InvalidOperationException("请先选择数据包目标世界。"),
        _=>throw new InvalidDataException("不支持直接安装此资源类型。")
    };
    public async Task InstallAsync(HorizonProject project,HorizonRelease release,HorizonContentIndex index,JsonElement content,string minecraft,string game,string? world,IProgress<string>? progress,CancellationToken ct)
    {
        ExperienceFiles.RejectLinks(game);Directory.CreateDirectory(game);
        var stage=ExperienceFiles.Child(game,".fangyu-install-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(stage);
        var paths=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);var records=Installed(game).ToList();var previous=records.ToDictionary(RegistrationKey);
        void Register(HorizonInstalledContent item)
        {
            records.RemoveAll(old=>RegistrationKey(old)==RegistrationKey(item));
            records.Add(item);
        }
        try
        {
            async Task Add(HorizonProject p,HorizonRelease r,bool on=true)
            {
                var problem=Compatibility(p,r,index,content,minecraft);if(problem.Length>0)throw new InvalidOperationException(problem);
                if(!AllowedUrl(p,r))throw new InvalidDataException("资源下载地址不属于官方登记的发布仓库。");
                if(r.File.Size is <=0 or >67108864)throw new InvalidDataException("资源包超过 64 MB 上限。");
                progress?.Report("正在下载并校验 "+p.Name+" "+r.Version);
                using var input=await http.GetStreamAsync(r.File.Url,ct).ConfigureAwait(false);
                using var buffer=new MemoryStream();var chunk=new byte[81920];int read;
                while((read=await input.ReadAsync(chunk,ct).ConfigureAwait(false))>0){if(buffer.Length+read>r.File.Size)throw new InvalidDataException("资源下载大小超过索引。");await buffer.WriteAsync(chunk.AsMemory(0,read),ct).ConfigureAwait(false);}
                var bytes=buffer.ToArray();VerifyFile(p,r,bytes);
                using var archive=new ZipArchive(new MemoryStream(bytes),ZipArchiveMode.Read);ValidatePackage(p,r,archive);
                if(p.Kind=="modpack")
                {
                    var manifest=Manifest(archive,"horizon-modpack.toml");
                    var mods=manifest.TryGetValue("mods",out var value)?value as TomlTableArray:null;
                    var requirements=r.Requires??[];
                    if((mods?.Count??0)!=requirements.Length)throw new InvalidDataException("整合包依赖与索引不一致。");
                    var seen=new HashSet<string>();
                    foreach(var mod in mods??new TomlTableArray())
                    {
                        var id=Text(mod,"id");var version=Text(mod,"version");var sha=Text(mod,"sha256");
                        if(!seen.Add(id)||!requirements.Any(x=>x.Id==id&&x.Version==version&&x.Sha256==sha))throw new InvalidDataException("整合包依赖校验失败。");
                        var dependency=index.Projects.SingleOrDefault(x=>x.Id==id&&x.Kind=="mod")??throw new InvalidDataException("整合包依赖不在当前兼容模组索引中："+id);
                        var depRelease=dependency.Versions.SingleOrDefault(x=>x.Version==version&&x.File.Sha256==sha)??throw new InvalidDataException("整合包依赖版本已不可用："+id);
                        await Add(dependency,depRelease,!mod.TryGetValue("on",out var enabled)||enabled is true);
                    }
                    long size=0;var overrides=new List<string>();
                    foreach(var entry in archive.Entries.Where(e=>e.FullName.StartsWith("overrides/",StringComparison.Ordinal)&&!e.FullName.EndsWith('/')))
                    {
                        var relative=entry.FullName[10..];var parts=relative.Split('/');
                        var allowed=relative is "options.txt" or "horizon-graphics.txt" or "horizon-extras.txt"||parts.Length==2&&parts[0]=="resourcepacks"&&parts[1].EndsWith(".zip",StringComparison.OrdinalIgnoreCase)||parts.Length>3&&parts[0]=="horizon-mods"&&parts[1]==".horizon-mod-data"&&seen.Contains(parts[2]);
                        if(!allowed||entry.Length>67108864||(size+=entry.Length)>268435456)throw new InvalidDataException("整合包覆盖文件超出允许范围或大小。");
                        var file=ExperienceFiles.Child(stage,"files/"+relative);Directory.CreateDirectory(Path.GetDirectoryName(file)!);entry.ExtractToFile(file,true);paths[relative]=file;overrides.Add(relative);
                    }
                    Register(new(p.Id,p.Name,p.Kind,r.Version,r.File.Sha256,overrides.ToArray(),on));
                }
                else
                {
                    var relative=ContentFile(p,r,world);var file=ExperienceFiles.Child(stage,"files/"+relative);Directory.CreateDirectory(Path.GetDirectoryName(file)!);await File.WriteAllBytesAsync(file,bytes,ct).ConfigureAwait(false);paths[relative]=file;
                    Register(new(p.Id,p.Name,p.Kind,r.Version,r.File.Sha256,[relative],on));
                }
            }
            await Add(project,release);
            if(project.Kind is "shader" or "shaderpack")records=records.Select(x=>x.Kind is "shader" or "shaderpack"&&x.Id!=project.Id?x with{Enabled=false}:x).ToList();
            // Stage settings with the payload so cancellation/failure cannot leave a half-installed pack.
            var changes=records.Where(x=>x.Kind!="modpack"&&(!previous.TryGetValue(RegistrationKey(x),out var old)||old!=x)).ToArray();
            var mods=changes.Where(x=>x.Kind=="mod").ToDictionary(x=>"mod."+Safe(x.Id),x=>x.Enabled);
            if(mods.Count>0)
            {
                var relative="horizon-mods.txt";var current=ExperienceFiles.Child(game,relative);
                var lines=(File.Exists(current)?File.ReadAllLines(current):[]).Where(l=>!mods.ContainsKey(l.Split(':',2)[0])).ToList();
                lines.AddRange(mods.Select(x=>x.Key+":"+(x.Value?"true":"false")));
                var settings=Path.Combine(stage,relative);await File.WriteAllLinesAsync(settings,lines,ct).ConfigureAwait(false);paths[relative]=settings;
            }
            foreach(var record in changes.Where(x=>x.Kind!="mod"))StageSettings(game,stage,paths,record,record.Enabled);
            var metadata=Path.Combine(stage,"content.json");ExperienceFiles.Write(metadata,records);paths[".fangyu-content.json"]=metadata;
            Commit(game,stage,paths,ct);
        }
        finally{ExperienceFiles.DeleteTree(stage,game);}
    }
    private static void StageSettings(string game,string stage,Dictionary<string,string> paths,HorizonInstalledContent item,bool enabled)
    {
        string Read(string relative)=>paths.TryGetValue(relative,out var staged)?File.ReadAllText(staged):File.Exists(ExperienceFiles.Child(game,relative))?File.ReadAllText(ExperienceFiles.Child(game,relative)):"";
        void Write(string relative,string text){var file=ExperienceFiles.Child(stage,"settings/"+relative);Directory.CreateDirectory(Path.GetDirectoryName(file)!);File.WriteAllText(file,text);paths[relative]=file;}
        void Line(string file,string key,string value)
        {var lines=Read(file).Split('\n').Where(l=>l.Length>0&&!l.StartsWith(key+":",StringComparison.Ordinal)).ToList();lines.Add(key+":"+value);Write(file,string.Join('\n',lines)+"\n");}
        var filename=Path.GetFileName(item.Files.FirstOrDefault()??"");
        switch(item.Kind)
        {
            case "mod":Line("horizon-mods.txt","mod."+Safe(item.Id),enabled?"true":"false");break;
            case "shader":case "shaderpack":
                if(enabled)Line("horizon-graphics.txt","pickedShaderPack",filename);
                else if(Read("horizon-graphics.txt").Split('\n').Any(l=>l.TrimEnd('\r')=="pickedShaderPack:"+filename))Line("horizon-graphics.txt","pickedShaderPack","");break;
            case "resourcepack":
                var old=Read("options.txt").Split('\n').FirstOrDefault(l=>l.StartsWith("resourcePacks:",StringComparison.Ordinal));
                var packs=old is null?new List<string>{"vanilla"}:JsonSerializer.Deserialize<List<string>>(old[14..])??["vanilla"];
                packs.RemoveAll(x=>x=="file/"+filename);if(enabled)packs.Add("file/"+filename);Line("options.txt","resourcePacks",JsonSerializer.Serialize(packs));break;
            case "datapack":
                var relative=Path.GetDirectoryName(item.Files[0])!.Replace('\\','/');var json=relative[..relative.LastIndexOf('/')]+"/datapacks.json";
                var text=Read(json);var options=text.Length==0?new Dictionary<string,List<string>>():JsonSerializer.Deserialize<Dictionary<string,List<string>>>(text)??new();
                foreach(var key in new[]{"enabled","disabled"}){if(!options.ContainsKey(key))options[key]=[];options[key].RemoveAll(x=>x=="file/"+filename);}
                options[enabled?"enabled":"disabled"].Add("file/"+filename);Write(json,JsonSerializer.Serialize(options));break;
        }
    }
    private static void Commit(string game,string stage,Dictionary<string,string> paths,CancellationToken ct)
    {
        var written=new List<(string Target,string? Backup)>();
        try
        {
            foreach(var (relative,source) in paths)
            {
                ct.ThrowIfCancellationRequested();var target=ExperienceFiles.Child(game,relative);ExperienceFiles.RejectLinks(target);Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var backup=File.Exists(target)?ExperienceFiles.Child(stage,"backup/"+relative):null;
                if(backup is not null){Directory.CreateDirectory(Path.GetDirectoryName(backup)!);File.Copy(target,backup);}
                File.Move(source,target,true);written.Add((target,backup));
            }
        }
        catch{foreach(var (target,backup) in written.AsEnumerable().Reverse()){if(backup is null)File.Delete(target);else File.Copy(backup,target,true);}throw;}
    }
    public static void Change(string game,HorizonInstalledContent item,bool? enabled)
    {
        ExperienceFiles.RejectLinks(game);var stage=ExperienceFiles.Child(game,".fangyu-install-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(stage);
        try
        {
            var paths=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);StageSettings(game,stage,paths,item,enabled??false);
            var records=Installed(game).Where(x=>RegistrationKey(x)!=RegistrationKey(item)).ToList();
            if(enabled==true&&item.Kind is "shader" or "shaderpack")records=records.Select(x=>x.Kind is "shader" or "shaderpack"?x with{Enabled=false}:x).ToList();
            if(enabled is {} on)records.Add(item with{Enabled=on});
            var metadata=Path.Combine(stage,"content.json");ExperienceFiles.Write(metadata,records);paths[".fangyu-content.json"]=metadata;
            var removed=new List<(string File,string Backup)>();
            try
            {
                if(enabled is null&&item.Kind!="modpack")foreach(var relative in item.Files)
                {
                    var file=ExperienceFiles.Child(game,relative);ExperienceFiles.RejectLinks(file);if(!File.Exists(file))continue;
                    var backup=ExperienceFiles.Child(stage,"removed/"+relative);Directory.CreateDirectory(Path.GetDirectoryName(backup)!);File.Move(file,backup);removed.Add((file,backup));
                }
                Commit(game,stage,paths,CancellationToken.None);
            }
            catch{foreach(var (file,backup) in removed)File.Move(backup,file);throw;}
        }
        finally{ExperienceFiles.DeleteTree(stage,game);}
    }
}
