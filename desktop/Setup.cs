using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows.Forms;

[assembly: AssemblyTitle("Установка Alo")]
internal static class Setup {
    static void Shortcut(string folder,string exe) {
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link=shell.CreateShortcut(Path.Combine(folder,"Alo.lnk"));
        link.TargetPath=exe;
        link.WorkingDirectory=Path.GetDirectoryName(exe);
        link.IconLocation=exe+",0";
        link.Save();
    }
    [STAThread]
    static void Main() {
        Application.EnableVisualStyles();
        if(MessageBox.Show("Установить Alo для текущего пользователя и создать ярлыки в меню «Пуск» и на рабочем столе?", "Установка Alo", MessageBoxButtons.OKCancel)!=DialogResult.OK)return;
        try {
            string builds=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SquadRadio","Builds");
            Directory.CreateDirectory(builds);
            using(var zip=Assembly.GetExecutingAssembly().GetManifestResourceStream("package")){
                string version;
                using(var hash=SHA256.Create())version=BitConverter.ToString(hash.ComputeHash(zip)).Replace("-","").Substring(0,16);
                string dest=Path.Combine(builds,version),exe=Path.Combine(dest,"Alo.exe");
                if(!File.Exists(exe)){
                    string stage=Path.Combine(builds,Guid.NewGuid().ToString());
                    Directory.CreateDirectory(stage);
                    try {
                        zip.Position=0;
                        using(var archive=new ZipArchive(zip,ZipArchiveMode.Read))foreach(var entry in archive.Entries){
                            if(entry.Name!=entry.FullName || entry.Name.Length==0)throw new InvalidDataException();
                            entry.ExtractToFile(Path.Combine(stage,entry.Name));
                        }
                        try{Directory.Move(stage,dest);}catch(IOException){if(!File.Exists(exe))throw;}
                    }finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
                }
                Shortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),exe);
                Shortcut(Environment.GetFolderPath(Environment.SpecialFolder.Programs),exe);
            }
            MessageBox.Show("Alo установлен. Открой его с рабочего стола или из меню «Пуск».","Alo");
        }catch(Exception e){MessageBox.Show("Установить Alo не удалось. "+e.Message,"Alo");}
    }
}
