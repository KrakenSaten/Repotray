using System.Drawing;

namespace KrakenSaten.Repotray;

/// <summary>Shared dark palette and small control factories.</summary>
internal static class Theme
{
    public static readonly Color Back = Color.FromArgb(16, 16, 20);
    public static readonly Color Panel = Color.FromArgb(23, 23, 29);
    public static readonly Color Border = Color.FromArgb(38, 38, 46);
    public static readonly Color Text = Color.FromArgb(232, 232, 236);
    public static readonly Color Muted = Color.FromArgb(154, 154, 165);
    public static readonly Color Green = Color.FromArgb(61, 214, 140);
    public static readonly Color Red = Color.FromArgb(255, 77, 77);
    public static readonly Color Amber = Color.FromArgb(245, 184, 61);
    public static readonly Color Orange = Color.FromArgb(255, 132, 76);
    public static readonly Color Cyan = Color.FromArgb(64, 184, 214);
    public static readonly Color Blue = Color.FromArgb(104, 142, 255);
    public static readonly Color Purple = Color.FromArgb(178, 128, 255);

    /// <summary>Section accent colours, in panel order: PR, Issues, Inbox, Dependabot, Usage.</summary>
    public static readonly Color[] SectionAccents = { Blue, Green, Amber, Red, Cyan };

    /// <summary>
    /// Flat dark button that sizes to its text. AutoSize + padding keeps the
    /// button from clipping at any display scaling level.
    /// </summary>
    public static Button MakeButton(string text)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(14, 5, 14, 5),
            FlatStyle = FlatStyle.Flat,
            BackColor = Panel,
            ForeColor = Text,
            Font = new Font("Segoe UI", 9f),
            Cursor = Cursors.Hand,
            TabStop = false,
            Margin = new Padding(0, 0, 8, 0),
        };
        button.FlatAppearance.BorderColor = Border;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(32, 32, 40);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(40, 40, 50);
        return button;
    }

    /// <summary>Dark drop-down colours; the default renderer paints light margins and borders.</summary>
    public sealed class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Panel;
        public override Color MenuBorder => Border;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Border;
    }
}