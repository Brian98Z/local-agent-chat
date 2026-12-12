using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;

internal static class Setup
{
    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        var assembly = Assembly.GetExecutingAssembly();
        string version = assembly.GetName().Version.ToString(3);
        string title = "安装 Agent 本地聊天室 " + version;
        try
        {
            string target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "LocalAgentChat", version);
            if (args.Length == 2 && args[0] == "--install-to") target = Path.GetFullPath(args[1]);
            else if (args.Length != 0) throw new ArgumentException("指定安装位置：--install-to 新目录");
            if (Directory.Exists(target) || File.Exists(target))
                throw new IOException("安装位置已存在，不覆盖程序或数据。请使用新目录。\n" + target);
            if (MessageBox.Show("安装到当前用户可写的新目录：\n" + target +
                "\n\n需已安装 Node.js 22.13 或更高版本。不会迁移旧数据、修改快捷方式或启动服务。\n\n继续安装？",
                title, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return 2;
            CheckNode();
            string staging = target + ".install-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(staging);
            try
            {
                using (var stream = assembly.GetManifestResourceStream("client.zip"))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    foreach (var entry in zip.Entries)
                    {
                        string file = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                        if (!file.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("无效的安装文件路径。");
                        Directory.CreateDirectory(Path.GetDirectoryName(file));
                        entry.ExtractToFile(file, false);
                    }
                }
                Directory.Move(staging, target);
            }
            finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            MessageBox.Show("安装完成。请在以下目录双击 LocalAgentChat.exe：\n" + target +
                "\n\n如需沿用旧数据，请先按 README.md 迁移，再启动。", title);
            return 0;
        }
        catch (Exception e) { MessageBox.Show(e.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
    }

    static void CheckNode()
    {
        foreach (string folder in Environment.GetEnvironmentVariable("PATH").Split(';'))
        {
            string dir = folder.Trim().Trim('"');
            if (!Path.IsPathRooted(dir)) continue;
            string exe = Path.Combine(dir, "node.exe");
            if (!File.Exists(exe)) continue;
            var info = FileVersionInfo.GetVersionInfo(exe);
            if (info.FileMajorPart > 22 || (info.FileMajorPart == 22 && info.FileMinorPart >= 13)) return;
            break;
        }
        throw new InvalidOperationException("请先安装 Node.js 22.13 或更高版本并加入 PATH，再运行安装程序。");
    }
}
