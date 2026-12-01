using Tapti.LabConnector.Core;
using Tapti.LabConnector.Core.Storage;

namespace Tapti.LabConnector.Settings;

/// <summary>The one window: Connection, Status, Live log, Test message.</summary>
internal sealed class MainForm : Form
{
    public MainForm(ConnectorPaths paths, ConnectorSettingsStore store)
    {
        Text = $"Tapti Lab Connector {ConnectorVersion.Current}";
        // The Tapti logo embedded in the exe (ApplicationIcon) — title bar and taskbar.
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(920, 680);
        MinimumSize = new Size(760, 560);
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Dpi;

        var connection = new ConnectionTab(paths, store);
        var test = new TestMessageTab(paths, store);
        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(12, 4) };
        tabs.TabPages.Add(Page("Connection", connection));
        tabs.TabPages.Add(Page("Status", new StatusTab(paths)));
        tabs.TabPages.Add(Page("Live log", new LiveLogTab(paths)));
        tabs.TabPages.Add(Page("Test message", test));
        Controls.Add(tabs);

        connection.SettingsChanged += test.RefreshTargets;
        tabs.SelectedIndexChanged += (_, _) =>
        {
            if (tabs.SelectedTab?.Controls[0] == test)
            {
                test.RefreshTargets();
            }
        };
    }

    private static TabPage Page(string title, Control content)
    {
        var page = new TabPage(title) { UseVisualStyleBackColor = true };
        page.Controls.Add(content);
        return page;
    }
}
