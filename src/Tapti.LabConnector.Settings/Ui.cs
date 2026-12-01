namespace Tapti.LabConnector.Settings;

/// <summary>Small shared layout helpers so every tab looks the same.</summary>
internal static class Ui
{
    public static readonly Color ErrorColor = Color.Firebrick;
    public static readonly Color OkColor = Color.SeaGreen;
    public static readonly Color MutedColor = SystemColors.GrayText;

    public static Label Caption(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 8, 12, 3),
    };

    public static Label Value(string text = "") => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 8, 3, 3),
    };

    /// <summary>A wrapping message line (errors, results, notes).</summary>
    public static Label Message(Color? color = null) => new()
    {
        AutoSize = true,
        MaximumSize = new Size(760, 0),
        ForeColor = color ?? SystemColors.ControlText,
        Margin = new Padding(3, 4, 3, 6),
    };

    public static void Show(Label label, string? text, Color color)
    {
        label.Text = text ?? string.Empty;
        label.ForeColor = color;
        label.Visible = !string.IsNullOrEmpty(text);
    }

    public static TableLayoutPanel Grid(int columns)
    {
        var grid = new TableLayoutPanel
        {
            ColumnCount = columns,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            Padding = new Padding(4),
        };
        for (var i = 0; i < columns; i++)
        {
            grid.ColumnStyles.Add(new ColumnStyle(i == columns - 1 ? SizeType.Percent : SizeType.AutoSize, 100));
        }
        return grid;
    }

    public static Button Button(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Padding = new Padding(10, 3, 10, 3),
        Margin = new Padding(3, 6, 3, 3),
    };
}
