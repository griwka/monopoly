using System.IO.Compression;
using System.Security.Cryptography;
using Alo.Setup.Core;
var sandbox=Path.Combine(Path.GetTempPath(),"alo-setup-test-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(sandbox);
int passed=0, failed=0;
void Check(string name, Action action){try{action();Console.WriteLine("PASS "+name);passed++;}catch(Exception e){Console.WriteLine("FAIL "+name+": "+e);failed++;}}
void Assert(bool value){if(!value)throw new Exception("Assertion failed");}
void Reject(Action a){try{a();}catch(InvalidDataException){return;}catch(IOException){return;}throw new Exception("Expected rejection");}
MemoryStream Zip(params (string Name,string Text)[] files){var m=new MemoryStream();using(var z=new ZipArchive(m,ZipArchiveMode.Create,true))foreach(var (name,text) in files){var e=z.CreateEntry(name);using var w=new StreamWriter(e.Open());w.Write(text);}m.Position=0;return m;}
InstallResult Install(string root,params (string Name,string Text)[] files){using var m=Zip(files);return PayloadInstaller.Install(m,Convert.ToHexString(SHA256.HashData(m.ToArray())),root);}
string NewRoot()=>Path.Combine(sandbox,Guid.NewGuid().ToString("N"));
try{
 Check("valid nested payload and exact content",()=>{var r=Install(NewRoot(),("Alo.exe","demo"),("Assets/test.txt","Alo"));Assert(File.ReadAllText(r.Executable)=="demo"&&File.ReadAllText(Path.Combine(r.ReleaseDirectory,"Assets","test.txt"))=="Alo");});
 Check("update retains previous release",()=>{var root=NewRoot();var a=Install(root,("Alo.exe","old"));var b=Install(root,("Alo.exe","new"));Assert(a.ReleaseDirectory!=b.ReleaseDirectory&&File.ReadAllText(a.Executable)=="old"&&File.ReadAllText(b.Executable)=="new");});
 Check("unowned nonempty folder preserved",()=>{var root=NewRoot();Directory.CreateDirectory(root);var f=Path.Combine(root,"user.txt");File.WriteAllText(f,"keep");Reject(()=>Install(root,("Alo.exe","demo")));Assert(File.ReadAllText(f)=="keep");});
 Check("wrong hash rejected before root creation",()=>{var root=NewRoot();using var m=Zip(("Alo.exe","demo"));Reject(()=>PayloadInstaller.Install(m,new string('0',64),root));Assert(!Directory.Exists(root));});
 Check("missing executable rejected",()=>Reject(()=>Install(NewRoot(),("readme.txt","demo"))));
 foreach(var bad in new[]{"../escape","/absolute","C:/absolute","x\\..\\evil","Assets/../evil","Assets//evil","a:stream","AUX.txt","COM1","trailing.","trailing ","Assets/./file"}){var copy=bad;Check("reject "+copy,()=>Reject(()=>PayloadInstaller.ValidateRelative(copy)));}
 Check("duplicate case insensitive file",()=>Reject(()=>Install(NewRoot(),("Alo.exe","a"),("ALO.EXE","b"))));
 Check("file directory conflict",()=>Reject(()=>Install(NewRoot(),("Alo.exe","a"),("Assets","b"),("assets/file.txt","c"))));
 Check("cancelled before writing",()=>{var root=NewRoot();using var m=Zip(("Alo.exe","demo"));using var token=new CancellationTokenSource();token.Cancel();try{PayloadInstaller.Install(m,Convert.ToHexString(SHA256.HashData(m.ToArray())),root,token:token.Token);throw new Exception("Expected cancellation");}catch(OperationCanceledException){Assert(!Directory.Exists(root));}});
 Check("symlink zip record rejected",()=>{using var m=new MemoryStream();using(var z=new ZipArchive(m,ZipArchiveMode.Create,true)){var e=z.CreateEntry("Alo.exe");e.ExternalAttributes=unchecked((int)0xA1FF0000);using var w=new StreamWriter(e.Open());w.Write("target");}Reject(()=>PayloadInstaller.Install(m,Convert.ToHexString(SHA256.HashData(m.ToArray())),NewRoot()));});
 Check("ownership, update and uninstall preserve unrelated files",()=>
 {
     var root=NewRoot();
     var first=Install(root,("Alo.exe","first"));
     var notes=Path.Combine(root,"notes.txt");
     File.WriteAllText(notes,"keep");
     var second=Install(root,("Alo.exe","second"),("Assets/test.txt","payload"));
     var local=Path.Combine(second.ReleaseDirectory,"local.txt");
     File.WriteAllText(local,"keep here");
     Assert(PayloadInstaller.RemoveRelease(root,second.ReleaseDirectory));
     Assert(!File.Exists(second.Executable) && File.ReadAllText(local)=="keep here");
     Assert(File.ReadAllText(notes)=="keep" && File.ReadAllText(first.Executable)=="first");
     Assert(PayloadInstaller.RemoveRelease(root,first.ReleaseDirectory) && !Directory.Exists(first.ReleaseDirectory));
 });
}finally{Directory.Delete(sandbox,true);}
Console.WriteLine($"RESULT {passed}/{passed+failed} setup core tests passed");return failed==0?0:1;
