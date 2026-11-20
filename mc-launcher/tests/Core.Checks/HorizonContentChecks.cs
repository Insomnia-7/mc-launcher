using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Launcher.Infrastructure.Horizon;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math.EC.Rfc8032;

internal static class HorizonContentChecks
{
    public static async Task Run(Action<string,bool,string?> check,bool live=false)
    {
        void Check(string name,bool ok)=>check(name,ok,null);
        var root=Path.Combine(Path.GetTempPath(),"rust-content-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            byte[] Zip(params (string Path,string Text)[] files)
            {using var memory=new MemoryStream();using(var zip=new ZipArchive(memory,ZipArchiveMode.Create,true))foreach(var (path,text) in files){using var writer=new StreamWriter(zip.CreateEntry(path).Open());writer.Write(text);}return memory.ToArray();}
            var bytes=Zip(("horizon-mod.toml","id='test_mod'\nname='Test'\nversion='1.0'\napi='0.2'\nside='both'\ncapabilities=['registries']"));
            var release=new HorizonRelease("1.0","0.2","26.3","2026-11-18",new("test.hmod","https://github.com/horizon-rust/horizon-mods/releases/download/test_mod-1.0/test.hmod",bytes.Length,Convert.ToHexStringLower(SHA256.HashData(bytes)),null),null,"both",["registries"]);
            var project=new HorizonProject("test_mod","mod","Test","Test","Test","https://github.com/example/mod",null,[],[release]);
            var index=new HorizonContentIndex(1,[project],[]);
            using var api=JsonDocument.Parse("""{"index":{"schema":1},"mod":{"api":["0.2"]},"modpack":{"format":1},"resourcepack":{"format":[97,1]},"datapack":{"format":[121,0]},"shader":{"schema":1,"api":["0.1"]}}""");
            var content=api.RootElement;using var http=new HttpClient(new Handler(bytes));var client=new HorizonContent(http);
            Check("Rust 包地址接受登记的官方发布",HorizonContent.AllowedUrl(project,release));
            Check("Rust 包拒绝其他仓库",!HorizonContent.AllowedUrl(project,release with{File=release.File with{Url="https://github.com/other/repo/releases/download/a/test.hmod"}}));
            Check("Rust 模组按构建声明 API 判断兼容",HorizonContent.Compatibility(project,release,index,content,"26.3")=="");
            Check("Rust 模组拒绝不兼容 API",HorizonContent.Compatibility(project,release with{Api="8.0"},index,content,"26.3").Length>0);
            Check("Rust 原生源码不当作可直接运行的内容包",HorizonContent.Compatibility(project with{Kind="native-mod"},release,index,content,"26.3").Contains("重建"));
            Check("Rust 撤回文件被拒绝",HorizonContent.Compatibility(project,release,index with{Revoked=[new(project.Id,null,"withdrawn")]},content,"26.3").Contains("撤回"));
            await client.InstallAsync(project,release,index,content,"26.3",root,null,null,CancellationToken.None);
            Check("Rust 模组安装到独立内容目录并启用",File.Exists(Path.Combine(root,"horizon-mods","test_mod.hmod"))&&File.ReadAllText(Path.Combine(root,"horizon-mods.txt")).Contains("mod.test_mod:true"));
            Check("Rust 安装不产生 Java mods 目录",!Directory.Exists(Path.Combine(root,"mods")));
            var installed=HorizonContent.Installed(root).Single();HorizonContent.Change(root,installed,false);
            Check("禁用保留文件并关闭声明",File.Exists(Path.Combine(root,installed.Files[0]))&&!HorizonContent.Installed(root).Single().Enabled&&File.ReadAllText(Path.Combine(root,"horizon-mods.txt")).Contains("mod.test_mod:false"));
            HorizonContent.Change(root,installed,true);HorizonContent.Change(root,installed,null);
            Check("删除清理资源文件和记录",!File.Exists(Path.Combine(root,installed.Files[0]))&&HorizonContent.Installed(root).Count==0);
            var rejected=false;try{HorizonContent.VerifyFile(project,release,bytes.Concat(new byte[]{0}).ToArray());}catch(InvalidDataException){rejected=true;}Check("拒绝大小或哈希不符的文件",rejected);
            var key=new byte[32];for(var i=0;i<key.Length;i++)key[i]=(byte)(i+1);var pub=new byte[32];Ed25519.GeneratePublicKey(key,0,pub,0);
            var publicBytes=new byte[42];Encoding.ASCII.GetBytes("Ed").CopyTo(publicBytes,0);pub.CopyTo(publicBytes,10);
            foreach(var algorithm in new[]{"Ed","ED"})
            {
                var message=bytes;
                if(algorithm=="ED"){var hash=new Blake2bDigest(512);hash.BlockUpdate(bytes,0,bytes.Length);message=new byte[64];hash.DoFinal(message,0);}
                var sig=new byte[74];Encoding.ASCII.GetBytes(algorithm).CopyTo(sig,0);Ed25519.Sign(key,0,message,0,message.Length,sig,10);
                var trusted=sig.Skip(10).Concat(Encoding.UTF8.GetBytes("test" )).ToArray();var global=new byte[64];Ed25519.Sign(key,0,trusted,0,trusted.Length,global,0);
                var text="untrusted comment: test\n"+Convert.ToBase64String(sig)+"\ntrusted comment: test\n"+Convert.ToBase64String(global);
                HorizonContent.VerifySignature(bytes,Convert.ToBase64String(publicBytes),text);Check("作者签名支持 "+algorithm,true);
                rejected=false;try{HorizonContent.VerifySignature([1,2,3],Convert.ToBase64String(publicBytes),text);}catch(InvalidDataException){rejected=true;}Check("签名拒绝篡改 "+algorithm,rejected);
            }
            File.Delete(Path.Combine(root,"horizon-mods.txt"));Directory.CreateDirectory(Path.Combine(root,"horizon-mods.txt"));
            rejected=false;try{await client.InstallAsync(project,release,index,content,"26.3",root,null,null,CancellationToken.None);}catch(IOException){rejected=true;}catch(UnauthorizedAccessException){rejected=true;}
            Check("安装落盘失败回滚资源且不残留临时目录",rejected&&!File.Exists(Path.Combine(root,"horizon-mods","test_mod.hmod"))&&!Directory.EnumerateDirectories(root,".fangyu-install-*").Any());Directory.Delete(Path.Combine(root,"horizon-mods.txt"));
            var packBytes=Zip(("horizon-modpack.toml","format=1\nid='test_pack'\nversion='1.0'\ngame='26.3'\n[[mods]]\nid='test_mod'\nversion='1.0'\nsha256='"+release.File.Sha256+"'"),("overrides/options.txt","renderDistance:12\n"));
            var packRelease=release with{Api="1",File=new("test.hpack","https://github.com/horizon-rust/horizon-mods/releases/download/test_pack-1.0/test.hpack",packBytes.Length,Convert.ToHexStringLower(SHA256.HashData(packBytes)),null),Requires=[new("test_mod","1.0",release.File.Sha256)],Side=null,Capabilities=null};
            var pack=project with{Id="test_pack",Kind="modpack",Versions=[packRelease]};using var packHttp=new HttpClient(new Handler(bytes,packBytes));
            await new HorizonContent(packHttp).InstallAsync(pack,packRelease,index with{Projects=[project,pack]},content,"26.3",root,null,null,CancellationToken.None);
            Check("Rust 整合包解析依赖并安装覆盖配置",HorizonContent.Installed(root).Count==2&&File.Exists(Path.Combine(root,"horizon-mods","test_mod.hmod"))&&File.ReadAllText(Path.Combine(root,"options.txt")).Contains("renderDistance:12"));
            foreach(var kind in new[]{"resourcepack","datapack","shader","shaderpack"})
            {
                var id="test_"+kind;var format=kind switch{"resourcepack"=>"97","datapack"=>"121","shader"=>"0.1",_=>""};
                var fileBytes=kind switch
                {
                    "resourcepack"=>Zip(("pack.mcmeta","{\"pack\":{\"pack_format\":97,\"description\":\"test\"}}")),
                    "datapack"=>Zip(("pack.mcmeta","{\"pack\":{\"pack_format\":121,\"description\":\"test\"}}"),("data/test/function/test.mcfunction","say test")),
                    "shader"=>Zip(("horizon-shaders.toml","schema=1\nid='test_shader'\nversion='1.0'\napi='0.1'")),
                    _=>Zip(("shaders/test.vsh","void main(){}"))
                };
                var resourceRelease=release with{Api=format,File=new(id+".zip","https://github.com/horizon-rust/horizon-mods/releases/download/"+id+"-1.0/"+id+".zip",fileBytes.Length,Convert.ToHexStringLower(SHA256.HashData(fileBytes)),null),Side=null,Capabilities=null};
                var resourceProject=project with{Id=id,Kind=kind,Versions=[resourceRelease]};using var resourceHttp=new HttpClient(new Handler(fileBytes));
                await new HorizonContent(resourceHttp).InstallAsync(resourceProject,resourceRelease,index with{Projects=[resourceProject]},content,"26.3",root,"Test World",null,CancellationToken.None);
                var record=HorizonContent.Installed(root).Single(x=>x.Id==id);Check("Rust "+kind+" 安装到正确目录",File.Exists(Path.Combine(root,record.Files[0]))&&(kind!="datapack"||record.Files[0].StartsWith("saves/Test World/datapacks/")));
                if(kind=="datapack")
                {
                    await new HorizonContent(resourceHttp).InstallAsync(resourceProject,resourceRelease,index with{Projects=[resourceProject]},content,"26.3",root,"Second World",null,CancellationToken.None);
                    var copies=HorizonContent.Installed(root).Where(x=>x.Id==id).ToArray();
                    Check("同一 Rust 数据包在不同世界有独立登记",copies.Length==2);
                    if(copies.Length==2)
                    {
                        var other=copies.Single(x=>x.Files[0].StartsWith("saves/Second World/"));
                        HorizonContent.Change(root,other,null);
                        Check("删除第二个世界的数据包不影响第一个世界",HorizonContent.Installed(root).Any(x=>x.Id==id&&x.Files[0]==record.Files[0])&&File.Exists(Path.Combine(root,record.Files[0])));
                    }
                }
                HorizonContent.Change(root,record,false);Check("Rust "+kind+" 可禁用和删除",!HorizonContent.Installed(root).Single(x=>x.Id==id).Enabled);HorizonContent.Change(root,record,null);
            }
            if(live)
            {
                using var network=new HttpClient();network.DefaultRequestHeaders.UserAgent.ParseAdd("Fangyu-Rust-Content-Checks/1.0");var official=new HorizonContent(network);var liveIndex=await official.LoadAsync(CancellationToken.None);
                var real=liveIndex.Projects.First(p=>p.Id=="flesh_to_leather");var version=real.Versions[0];var data=await network.GetByteArrayAsync(version.File.Url);
                HorizonContent.VerifyFile(real,version,data);using var zip=new ZipArchive(new MemoryStream(data));HorizonContent.ValidatePackage(real,version,zip);
                Check("官方索引真实模组通过哈希、作者签名和清单校验",true);
            }
        }
        finally{Directory.Delete(root,true);}
    }
    private sealed class Handler(byte[] mod,byte[]? pack=null):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(request.RequestUri!.AbsolutePath.EndsWith(".hpack")?pack!:mod)});}
}
