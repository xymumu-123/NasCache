namespace NasCache.Gui;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.Message, "NasCache 出错", MessageBoxButtons.OK, MessageBoxIcon.Error);

        var autoStart = args.Any(arg => arg.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
        Application.Run(new MainForm(autoStart));
    }
}
