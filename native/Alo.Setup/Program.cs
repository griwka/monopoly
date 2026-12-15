using System.Windows.Forms;
namespace Alo.Setup;
internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Deployment deployment;
        try
        {
            if (args.Length == 0 || args is ["--downloaded"])
            {
                if (args.Length == 1) Deployment.QueueDownloadCleanup();
                Application.Run(new SetupForm(new()));
                return 0;
            }
            if (args is ["--isolated-test", var scope] && Guid.TryParseExact(scope, "N", out var test) && test != Guid.Empty)
            {
                Application.Run(new SetupForm(new(test)));
                return 0;
            }
            if (args[0] == "--uninstall" && args.Length <= 2)
            {
                deployment = new(args.Length == 2 ? TestScope(args[1]) : null);
                return deployment.BeginUninstall();
            }
            if (args[0] == "--uninstall-worker" && args.Length is 2 or 3 && int.TryParse(args[1], out var parent) && parent > 0 &&
                Path.GetFileName(Environment.ProcessPath)?.StartsWith("Alo-Remove-", StringComparison.Ordinal) == true)
            {
                deployment = new(args.Length == 3 ? TestScope(args[2]) : null);
                return deployment.FinishUninstall(parent);
            }
            throw new ArgumentException("Недопустимый режим установщика Alo.");
        }
        catch (Exception error)
        {
            if (args is ["--uninstall-worker", _, var value] && Guid.TryParseExact(value, "N", out var scope))
            {
                var testDirectory = new Deployment(scope).TestDirectory!;
                if (Directory.Exists(testDirectory))
                    try { File.WriteAllText(Path.Combine(testDirectory, "uninstall-error.txt"), error.Message); } catch (IOException) { }
            }
            if (args.Length <= 1 || args[0] is not ("--uninstall" or "--uninstall-worker") || args.Length == 2 && args[0] == "--uninstall-worker")
                MessageBox.Show(error.Message, "Установщик Alo", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static Guid TestScope(string value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty ? id :
        throw new ArgumentException("Недопустимая область тестовой установки.");
}
