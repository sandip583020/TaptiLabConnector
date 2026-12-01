using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ShowUnexpected(e.Exception);

        var paths = ConnectorPaths.Default;
        try
        {
            paths.EnsureCreated();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                $"Cannot open {paths.Root}: {ex.Message}\n\nStart Tapti Lab Connector Settings as an administrator.",
                "Tapti Lab Connector",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        var store = new ConnectorSettingsStore(paths, new DpapiSecretProtector());
        Application.Run(new MainForm(paths, store));
    }

    private static void ShowUnexpected(Exception exception) =>
        MessageBox.Show(
            $"Something went wrong: {exception.Message}\n\nThe settings were not changed. If this keeps happening, send the files in the logs folder to Tapti support.",
            "Tapti Lab Connector",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
}
