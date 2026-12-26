using System.Drawing;
using System.Globalization;

namespace KrakenSaten.GitHubTray;

/// <summary>
/// Compact dark settings dialog. Edits a clone of the current settings; on OK the
/// validated result is raised via <see cref="SettingsSaved"/> and persisted by the
/// controller. Content-driven AutoSize layout: nothing clips at any scaling.
/// </summary>
public sealed class SettingsForm : DpiScaledForm
{
    private readonly TextBox _interval = null!;
    private readonly CheckBox _startWithWindows = null!;
    private readonly Label _error = null!;

    public event Action<AppSettings>? SettingsSaved;

    public SettingsForm(AppSettings current, Action openLogFolder)
    {
        // Explicit DPI scaling via DpiScaledForm.
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9F);
        Text = "Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        ClientSize = new Size(380, 250);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            BackColor = Theme.Back,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        Controls.Add(root);

        int row = 0;
        void AddAutoSizeRow() => root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        AddAutoSizeRow();
        _interval = MakeTextBox(current.PollIntervalSeconds.ToString(CultureInfo.InvariantCulture));
        root.Controls.Add(MakeFieldRow($"Polling interval (seconds, {AppSettings.MinIntervalSeconds}–{AppSettings.MaxIntervalSeconds})", _interval), 0, row++);

        AddAutoSizeRow();
        var hint = new Label
        {
            AutoSize = true,
            ForeColor = Theme.Muted,
            Font = new Font("Segoe UI", 8.25f),
            BackColor = Theme.Back,
            Margin = new Padding(16, 6, 16, 10),
            Text = "How often GitHub is checked for pull requests, issues, notifications and " +
                   "Dependabot alerts. Conditional requests keep rate-limit usage low.",
        };
        root.Controls.Add(hint, 0, row++);

        AddAutoSizeRow();
        _startWithWindows = new CheckBox
        {
            AutoSize = true,
            Text = "Start with Windows",
            ForeColor = Theme.Text,
            BackColor = Theme.Back,
            Checked = current.StartWithWindows,
            Margin = new Padding(16, 4, 0, 4),
        };
        root.Controls.Add(_startWithWindows, 0, row++);

        AddAutoSizeRow();
        var logsRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            BackColor = Theme.Back,
            Margin = new Padding(16, 8, 16, 4),
        };
        var logsButton = Theme.MakeButton("Open log folder");
        logsButton.Click += (_, _) => openLogFolder();
        logsRow.Controls.Add(logsButton);
        root.Controls.Add(logsRow, 0, row++);

        AddAutoSizeRow();
        _error = new Label
        {
            AutoSize = true,
            ForeColor = Theme.Red,
            Font = new Font("Segoe UI", 8.25f),
            BackColor = Theme.Back,
            Margin = new Padding(16, 4, 16, 4),
            Text = string.Empty,
        };
        root.Controls.Add(_error, 0, row++);

        // Spacer keeps the buttons pinned to the bottom at any content height.
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var buttonRow = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Theme.Back,
        };
        buttonRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        buttonRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttonRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttonRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var okButton = Theme.MakeButton("OK");
        okButton.Margin = new Padding(8, 8, 8, 14);
        okButton.Click += (_, _) => TrySave();
        var cancelButton = Theme.MakeButton("Cancel");
        cancelButton.Margin = new Padding(0, 8, 16, 14);
        cancelButton.Click += (_, _) => Close();
        buttonRow.Controls.Add(okButton);
        buttonRow.SetColumn(okButton, 1);
        buttonRow.SetRow(okButton, 0);
        buttonRow.Controls.Add(cancelButton);
        buttonRow.SetColumn(cancelButton, 2);
        buttonRow.SetRow(cancelButton, 0);
        root.Controls.Add(buttonRow, 0, row + 1);

        AcceptButton = okButton;
        CancelButton = cancelButton;

        void UpdateWrapWidths()
        {
            int width = Math.Max(200, ClientSize.Width - 32);
            hint.MaximumSize = new Size(width, 0);
            _error.MaximumSize = new Size(width, 0);
        }

        Load += (_, _) => UpdateWrapWidths();
        SizeChanged += (_, _) => UpdateWrapWidths();
    }

    private static FlowLayoutPanel MakeFieldRow(string label, TextBox box)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            BackColor = Theme.Back,
            Margin = new Padding(16, 4, 16, 0),
        };
        row.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = Theme.Muted,
            Text = label,
            Margin = new Padding(0, 6, 10, 0),
        });
        row.Controls.Add(box);
        return row;
    }

    private static TextBox MakeTextBox(string text) => new()
    {
        Text = text,
        Width = 100,
        BackColor = Theme.Panel,
        ForeColor = Theme.Text,
        BorderStyle = BorderStyle.FixedSingle,
        Font = new Font("Segoe UI", 9f),
        Margin = new Padding(0, 2, 0, 2),
    };

    private void TrySave()
    {
        _error.Text = string.Empty;

        if (!int.TryParse(_interval.Text.Trim(), out int interval)
            || interval < AppSettings.MinIntervalSeconds
            || interval > AppSettings.MaxIntervalSeconds)
        {
            _error.Text = $"Enter a polling interval between {AppSettings.MinIntervalSeconds} " +
                          $"and {AppSettings.MaxIntervalSeconds} seconds.";
            return;
        }

        var result = new AppSettings
        {
            PollIntervalSeconds = interval,
            StartWithWindows = _startWithWindows.Checked,
        };
        result.Clamp();

        SettingsSaved?.Invoke(result);
        DialogResult = DialogResult.OK;
        Close();
    }
}