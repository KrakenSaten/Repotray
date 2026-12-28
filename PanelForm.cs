using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;

namespace KrakenSaten.Repotray;

/// <summary>
/// Borderless flyout panel anchored above the notification area (bottom-right of
/// the work area). Five custom-drawn sections — Pull requests, Issues, Inbox,
/// Dependabot, Usage — each with a header (glyph + name + count) and a scrollable
/// list (max 20 rows, then a "… N more" line). Rows show title, repo and relative
/// age; clicking a row raises <see cref="ItemClicked"/> with the github.com URL.
/// The Usage section differs: its header carries the month label and the monthly
/// gross/discount/net totals, and its rows are the top repositories by gross
/// amount (name + amount); clicking any of them opens the billing usage page.
///
/// DPI: the panel is fully custom-drawn, so it owns its scaling explicitly —
/// design metrics at 96 DPI are multiplied by the primary monitor's scale factor
/// (read from the monitor nearest the tray), and point-based fonts render at the
/// window DPI. Layout is recomputed on every show so a monitor change is picked up.
/// </summary>
public sealed class PanelForm : Form
{
    // Design metrics at 96 DPI.
    private const int DesignWidth = 400;
    private const int RowHeight = 34;
    private const int SectionHeaderHeight = 30;
    private const int MainHeaderHeight = 46;
    private const int FooterHeight = 30;
    private const int SectionGap = 6;
    private const int HPad = 14;
    private const int MaxRowsPerSection = 20;
    private const int MinVisibleRows = 3;
    private const int MaxVisibleRows = 6;
    private const int ScrollRowsPerNotch = 3;
    private const int ScreenMarginPx = 16; // physical px gap to the work-area edges

    private static readonly string[] SectionNames = { "Pull requests", "Issues", "Inbox", "Dependabot", "Usage" };

    private const int SectionCount = 5;
    private const int UsageSection = 4;

    /// <summary>Owner decision: the Usage list shows the top 5 repositories by gross amount.</summary>
    private const int UsageTopRepos = 5;

    private const string BillingUsageUrl = "https://github.com/settings/billing/usage";

    private readonly Font _mainHeaderFont;
    private readonly Font _headerFont;
    private readonly Font _titleFont;
    private readonly Font _subFont;
    private readonly Font _footerFont;

    private float _scale = 1f;
    private PollSnapshot _snapshot = new();
    private readonly int[] _scroll = new int[SectionCount];
    private int _visibleRows = MaxVisibleRows;
    private int _hoverSection = -1;
    private int _hoverRow = -1; // absolute index within the section's display list

    /// <summary>Raised with the github.com URL when a row is clicked.</summary>
    public event Action<string>? ItemClicked;

    public PanelForm()
    {
        // Fully custom-drawn + manual scaling; the built-in modes must not fight it.
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        DoubleBuffered = true;

        _mainHeaderFont = new Font("Segoe UI Semibold", 11f);
        _headerFont = new Font("Segoe UI Semibold", 9.5f);
        _titleFont = new Font("Segoe UI", 9f);
        _subFont = new Font("Segoe UI", 8f);
        _footerFont = new Font("Segoe UI", 8f);
    }

    /// <summary>Replaces the displayed data and repaints (called on the UI thread).</summary>
    public void UpdateSnapshot(PollSnapshot snapshot)
    {
        _snapshot = snapshot;
        // Section heights depend on the data, so re-derive size/position first
        // (PrepareForShow also re-clamps the scroll offsets), then repaint.
        PrepareForShow();
        Invalidate();
    }

    // --- positioning / DPI ---------------------------------------------------

    /// <summary>Recomputes scale, size and position for the current screen. Call before showing.</summary>
    public void PrepareForShow()
    {
        (Rectangle workArea, float scale) = GetPrimaryScreenInfo();
        _scale = scale;

        // How many rows fit per section given the available work-area height.
        double availableDesignHeight = (workArea.Height - ScreenMarginPx * 2) / (double)_scale;
        double fixedDesign = MainHeaderHeight + FooterHeight
                             + SectionCount * SectionHeaderHeight + SectionCount * SectionGap;
        double listSpace = availableDesignHeight - fixedDesign;
        int rows = (int)(listSpace / (SectionCount * RowHeight));
        _visibleRows = Math.Clamp(rows, MinVisibleRows, MaxVisibleRows);

        int totalDesign = MainHeaderHeight + FooterHeight;
        for (int s = 0; s < SectionCount; s++)
            totalDesign += SectionHeaderHeight + SectionListRows(s) * RowHeight + SectionGap;

        int width = (int)(DesignWidth * _scale);
        int height = (int)(totalDesign * _scale);
        Size = new Size(width, height);

        // Anchor above the notification area: bottom-right of the work area.
        int margin = (int)(ScreenMarginPx * _scale / 2);
        Location = new Point(
            Math.Max(workArea.Left, workArea.Right - width - margin),
            Math.Max(workArea.Top, workArea.Bottom - height - margin));

        ClampScroll();
    }

    private (Rectangle WorkArea, float Scale) GetPrimaryScreenInfo()
    {
        Rectangle workArea = Screen.PrimaryScreen?.WorkingArea ?? Rectangle.Empty;

        // Prefer the raw system work area (physical pixels) over the Screen cache.
        try
        {
            RECT rect = default;
            if (SystemParametersInfo(SpiGetWorkArea, 0, ref rect, 0)
                && rect.Right > rect.Left && rect.Bottom > rect.Top)
            {
                workArea = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            }
        }
        catch
        {
            // fall back to the Screen value above
        }

        if (workArea.IsEmpty) workArea = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;

        // Scale of the monitor nearest the bottom-right corner (where the tray is).
        float scale = 1f;
        try
        {
            POINT pt = new() { X = workArea.Right - 2, Y = workArea.Bottom - 2 };
            IntPtr monitor = MonitorFromPoint(pt, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero
                && GetDpiForMonitor(monitor, MonitorEffectiveDpi, out uint dpiX, out _) == 0
                && dpiX > 0)
            {
                scale = dpiX / 96f;
            }
        }
        catch
        {
            // keep scale = 1
        }

        if (scale <= 0f) scale = 1f;
        return (workArea, scale);
    }

    // --- geometry --------------------------------------------------------------

    private int Scaled(int designPx) => (int)(designPx * _scale);

    private Rectangle SectionHeaderRect(int section)
    {
        // Sections have variable heights (a sparse section reserves only the rows it
        // actually has), so the top offset accumulates the real heights of all
        // preceding sections instead of assuming a uniform section height.
        int top = MainHeaderHeight;
        for (int s = 0; s < section; s++)
            top += SectionHeaderHeight + SectionListRows(s) * RowHeight + SectionGap;
        return new Rectangle(Scaled(HPad), Scaled(top), Scaled(DesignWidth - 2 * HPad), Scaled(SectionHeaderHeight));
    }

    private Rectangle ListRect(int section)
    {
        Rectangle header = SectionHeaderRect(section);
        int top = header.Bottom;
        return new Rectangle(header.Left, top, header.Width, Scaled(SectionListRows(section) * RowHeight));
    }

    private IReadOnlyList<TrayItem> SectionItems(int section) => section switch
    {
        0 => _snapshot.PullRequests,
        1 => _snapshot.Issues,
        2 => _snapshot.Notifications,
        _ => _snapshot.DependabotAlerts,
    };

    private int DisplayCount(int section)
    {
        if (section == UsageSection) return UsageDisplayCount();

        int count = SectionItems(section).Count;
        int realRows = Math.Min(count, MaxRowsPerSection);
        return realRows + (count > MaxRowsPerSection ? 1 : 0);
    }

    // --- usage section geometry --------------------------------------------------

    /// <summary>Clickable per-repo rows: the top N by gross amount, descending (owner decision).</summary>
    private int UsageRowCount()
    {
        UsageData? usage = _snapshot.Usage;
        if (usage is null || usage.Unavailable || usage.ItemCount == 0) return 0;
        return Math.Min(usage.Repos.Count, UsageTopRepos);
    }

    /// <summary>Repos beyond the top-N rows: represented by the "… N more" line, never clickable.</summary>
    private int UsageMoreCount()
    {
        UsageData? usage = _snapshot.Usage;
        if (usage is null || usage.Unavailable || usage.ItemCount == 0) return 0;
        return usage.Repos.Count > UsageTopRepos ? usage.Repos.Count - UsageTopRepos : 0;
    }

    private int UsageDisplayCount() => UsageRowCount() + (UsageMoreCount() > 0 ? 1 : 0);

    /// <summary>Rows this section's list actually occupies: its content size capped at
    /// the scroll window. An empty section still gets one row for its placeholder text,
    /// so no section ever collapses to zero height.</summary>
    private int SectionListRows(int section)
    {
        int display = DisplayCount(section);
        return display == 0 ? 1 : Math.Min(display, _visibleRows);
    }

    private int MaxScroll(int section) => Math.Max(0, DisplayCount(section) - _visibleRows);

    private void ClampScroll()
    {
        for (int i = 0; i < SectionCount; i++)
            _scroll[i] = Math.Clamp(_scroll[i], 0, MaxScroll(i));
    }

    // --- hit testing ------------------------------------------------------------

    /// <summary>Returns (section, absoluteRow) for a client point, or (-1, -1).</summary>
    private (int Section, int Row) HitTest(Point clientPoint)
    {
        for (int i = 0; i < SectionCount; i++)
        {
            Rectangle list = ListRect(i);
            if (!list.Contains(clientPoint)) continue;

            int rowHeight = Scaled(RowHeight);
            int offset = (clientPoint.Y - list.Top) / Math.Max(1, rowHeight);
            int absolute = _scroll[i] + offset;
            if (absolute >= 0 && absolute < DisplayCount(i))
                return (i, absolute);
            return (-1, -1);
        }

        return (-1, -1);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        (int section, int row) = HitTest(e.Location);
        if (section < 0) return;

        if (section == UsageSection)
        {
            // Every usage row opens the billing usage page; the "… N more"
            // line is not clickable.
            if (row < UsageRowCount()) ItemClicked?.Invoke(BillingUsageUrl);
            return;
        }

        IReadOnlyList<TrayItem> items = SectionItems(section);
        // Only real rows are clickable; the "… N more" line is not.
        if (row >= Math.Min(items.Count, MaxRowsPerSection)) return;

        string url = items[row].Url;
        if (url.Length > 0)
        {
            ItemClicked?.Invoke(url);
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        (int section, _) = HitTest(e.Location);
        if (section < 0) return;

        int delta = e.Delta / 120 * -ScrollRowsPerNotch; // wheel up = scroll toward the top
        _scroll[section] = Math.Clamp(_scroll[section] + delta, 0, MaxScroll(section));
        Invalidate(ListRect(section));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        (int section, int row) = HitTest(e.Location);

        // Only real rows highlight: item sections cap at their item count, the
        // Usage section at its per-repo rows (the "… N more" line never does).
        if (section == UsageSection)
        {
            if (row >= UsageRowCount()) row = -1;
        }
        else if (section >= 0 && row >= Math.Min(SectionItems(section).Count, MaxRowsPerSection))
        {
            row = -1;
        }

        if (section != _hoverSection || row != _hoverRow)
        {
            int oldSection = _hoverSection;
            _hoverSection = section;
            _hoverRow = row;
            Invalidate();
            if (oldSection >= 0 && oldSection != section) Invalidate(ListRect(oldSection));
        }

        Cursor = row >= 0 ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverSection >= 0 || _hoverRow >= 0)
        {
            _hoverSection = -1;
            _hoverRow = -1;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    // --- painting ----------------------------------------------------------------

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Theme.Back);

        DrawMainHeader(g);
        for (int i = 0; i < SectionCount; i++)
            DrawSection(g, i);
        DrawFooter(g);

        // Subtle 1px border for definition.
        using (Pen border = new(Theme.Border))
            g.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    private void DrawMainHeader(Graphics g)
    {
        int height = Scaled(MainHeaderHeight);
        using (Brush divider = new SolidBrush(Theme.Border))
            g.FillRectangle(divider, Scaled(HPad), height - 1, ClientSize.Width - 2 * Scaled(HPad), 1);

        TextRenderer.DrawText(g, "Repotray", _mainHeaderFont,
            new Rectangle(Scaled(HPad), 0, ClientSize.Width - 2 * Scaled(HPad), height),
            Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

        // Repo count on the right, muted.
        string repos = _snapshot.Repos.Count > 0 ? $"{_snapshot.Repos.Count} repos" : string.Empty;
        if (repos.Length > 0)
        {
            TextRenderer.DrawText(g, repos, _footerFont,
                new Rectangle(Scaled(HPad), 0, ClientSize.Width - 2 * Scaled(HPad), height),
                Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
        }
    }

    private void DrawSection(Graphics g, int section)
    {
        Rectangle header = SectionHeaderRect(section);
        Rectangle list = ListRect(section);
        Color accent = Theme.SectionAccents[section];

        // Header glyph.
        int glyphSize = Scaled(16);
        var glyphRect = new Rectangle(header.Left, header.Top + (header.Height - glyphSize) / 2, glyphSize, glyphSize);
        DrawSectionGlyph(g, section, glyphRect, accent);

        int textLeft = glyphRect.Right + Scaled(8);
        if (section == UsageSection)
        {
            DrawUsageHeader(g, header, textLeft);
        }
        else
        {
            // Header name.
            TextRenderer.DrawText(g, SectionNames[section], _headerFont,
                new Rectangle(textLeft, header.Top, header.Width - (textLeft - header.Left) - Scaled(60), header.Height),
                Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

            // Count pill (right-aligned).
            DrawCountPill(g, header, SectionItems(section).Count, accent);
        }

        // Separator under the header.
        using (Pen separator = new(Theme.Border))
            g.DrawLine(separator, header.Left, header.Bottom, header.Right, header.Bottom);

        DrawSectionList(g, section, list);
    }

    private void DrawCountPill(Graphics g, Rectangle header, int count, Color accent)
    {
        string text = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Size measured = TextRenderer.MeasureText(g, text, _headerFont);
        int padX = Scaled(8);
        int pillWidth = measured.Width + padX * 2;
        int pillHeight = Scaled(18);
        var pill = new Rectangle(header.Right - pillWidth, header.Top + (header.Height - pillHeight) / 2, pillWidth, pillHeight);

        Color textColor = count > 0 ? accent : Theme.Muted;
        using (Brush fill = new SolidBrush(Color.FromArgb(38, accent)))
        using (Pen pen = new(Color.FromArgb(90, accent)))
        using (GraphicsPath path = RoundedRectanglePath(pill, Scaled(9)))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }

        TextRenderer.DrawText(g, text, _headerFont, pill, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }

    /// <summary>
    /// Usage header: section name + month label on the left, the monthly totals
    /// (gross / discount / net, dashboard currency convention) right-aligned.
    /// The totals appear only when real data is present; the month label falls
    /// back to the short form when the full form would squeeze the totals.
    /// </summary>
    private void DrawUsageHeader(Graphics g, Rectangle header, int textLeft)
    {
        UsageData? usage = _snapshot.Usage;
        bool showTotals = usage is not null && !usage.Unavailable && usage.ItemCount > 0;

        string totalsText = showTotals
            ? $"{Money.Format(usage!.GrossAmount)} gross · {Money.Format(usage.DiscountAmount)} discount · {Money.Format(usage.NetAmount)} net"
            : string.Empty;
        Size totalsSize = totalsText.Length > 0
            ? TextRenderer.MeasureText(g, totalsText, _footerFont)
            : Size.Empty;

        // Section name.
        var nameRect = new Rectangle(textLeft, header.Top,
            TextRenderer.MeasureText(g, SectionNames[UsageSection], _headerFont).Width + Scaled(2), header.Height);
        TextRenderer.DrawText(g, SectionNames[UsageSection], _headerFont, nameRect, Theme.Text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);

        // Month label: full form when it fits beside the totals, short form otherwise.
        int monthLimit = (totalsSize.Width > 0 ? header.Right - totalsSize.Width - Scaled(12) : header.Right)
                         - nameRect.Right - Scaled(6);
        string monthFull = UsageMonthLabel(false);
        string month = TextRenderer.MeasureText(g, monthFull, _footerFont).Width <= monthLimit
            ? monthFull
            : UsageMonthLabel(true);
        TextRenderer.DrawText(g, month, _footerFont,
            new Rectangle(nameRect.Right + Scaled(6), header.Top, Math.Max(0, monthLimit), header.Height),
            Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

        // Monthly totals (only with real data).
        if (totalsSize.Width > 0)
        {
            TextRenderer.DrawText(g, totalsText, _footerFont,
                new Rectangle(header.Right - totalsSize.Width, header.Top, totalsSize.Width, header.Height),
                Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.SingleLine);
        }
    }

    /// <summary>Month label from the fetched month, or the current local month when no data is loaded yet.</summary>
    private string UsageMonthLabel(bool shortForm)
    {
        UsageData? usage = _snapshot.Usage;
        int year, month;
        if (usage is not null && usage.Year >= 2000 && usage.Month is >= 1 and <= 12)
        {
            year = usage.Year;
            month = usage.Month;
        }
        else
        {
            DateTime now = DateTime.Now;
            year = now.Year;
            month = now.Month;
        }

        return new DateTime(year, month, 1)
            .ToString(shortForm ? "MMM yyyy" : "MMMM yyyy", CultureInfo.InvariantCulture);
    }

    private void DrawSectionList(Graphics g, int section, Rectangle list)
    {
        if (section == UsageSection)
        {
            DrawUsageList(g, list);
            return;
        }

        IReadOnlyList<TrayItem> items = SectionItems(section);
        int count = items.Count;
        int realRows = Math.Min(count, MaxRowsPerSection);
        bool hasMore = count > MaxRowsPerSection;
        int rowHeight = Scaled(RowHeight);

        Region oldClip = g.Clip;
        g.SetClip(list);

        if (count == 0)
        {
            TextRenderer.DrawText(g, "Nothing here right now.", _subFont,
                new Rectangle(list.Left + Scaled(6), list.Top, list.Width - Scaled(12), rowHeight),
                Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        }
        else
        {
            for (int j = 0; j < _visibleRows; j++)
            {
                int absolute = _scroll[section] + j;
                if (absolute >= DisplayCount(section)) break;

                int y = list.Top + j * rowHeight;
                var rowRect = new Rectangle(list.Left, y, list.Width, rowHeight);

                if (absolute < realRows)
                {
                    bool hovered = _hoverSection == section && _hoverRow == absolute;
                    DrawRow(g, items[absolute], rowRect, hovered);
                }
                else if (hasMore && absolute == realRows)
                {
                    DrawMoreLine(g, count - MaxRowsPerSection, rowRect);
                }
            }
        }

        g.Clip = oldClip;
    }

    private void DrawRow(Graphics g, TrayItem item, Rectangle rowRect, bool hovered)
    {
        if (hovered)
        {
            using Brush hoverBrush = new SolidBrush(Color.FromArgb(26, 255, 255, 255));
            Rectangle hoverRect = rowRect;
            hoverRect.Inflate(-2, -1);
            using GraphicsPath path = RoundedRectanglePath(hoverRect, Scaled(6));
            g.FillPath(hoverBrush, path);
        }

        int textLeft = rowRect.Left + Scaled(8);
        int textWidth = rowRect.Width - Scaled(16);

        // Title line.
        var titleRect = new Rectangle(textLeft, rowRect.Top + Scaled(3), textWidth, Scaled(16));
        DrawClippedText(g, item.Title, _titleFont, Theme.Text, titleRect);

        // Sub line: repo · relative age.
        string age = RelativeTime.Format(item.Timestamp, DateTimeOffset.Now);
        string sub = item.Repo.Length > 0
            ? (age.Length > 0 ? $"{item.Repo} · {age}" : item.Repo)
            : age;
        var subRect = new Rectangle(textLeft, rowRect.Top + Scaled(18), textWidth, Scaled(14));
        DrawClippedText(g, sub, _subFont, Theme.Muted, subRect);
    }

    private void DrawMoreLine(Graphics g, int moreCount, Rectangle rowRect)
    {
        string text = $"… {moreCount} more";
        TextRenderer.DrawText(g, text, _subFont,
            new Rectangle(rowRect.Left + Scaled(8), rowRect.Top, rowRect.Width - Scaled(16), rowRect.Height),
            Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    }

    // --- usage section list --------------------------------------------------------

    private void DrawUsageList(Graphics g, Rectangle list)
    {
        UsageData? usage = _snapshot.Usage;
        int rowHeight = Scaled(RowHeight);

        Region oldClip = g.Clip;
        g.SetClip(list);

        if (usage is null)
        {
            DrawUsagePlaceholder(g, list, "usage not loaded yet", rowHeight);
        }
        else if (usage.Unavailable)
        {
            DrawUsagePlaceholder(g, list, "usage unavailable", rowHeight);
        }
        else if (usage.ItemCount == 0)
        {
            DrawUsagePlaceholder(g, list, "no usage this month", rowHeight);
        }
        else
        {
            int rowCount = UsageRowCount();
            int moreCount = UsageMoreCount();

            for (int j = 0; j < _visibleRows; j++)
            {
                int absolute = _scroll[UsageSection] + j;
                if (absolute >= UsageDisplayCount()) break;

                int y = list.Top + j * rowHeight;
                var rowRect = new Rectangle(list.Left, y, list.Width, rowHeight);

                if (absolute < rowCount)
                {
                    bool hovered = _hoverSection == UsageSection && _hoverRow == absolute;
                    DrawUsageRow(g, usage.Repos[absolute], rowRect, hovered);
                }
                else if (moreCount > 0 && absolute == rowCount)
                {
                    DrawMoreLine(g, moreCount, rowRect);
                }
            }
        }

        g.Clip = oldClip;
    }

    private void DrawUsagePlaceholder(Graphics g, Rectangle list, string text, int rowHeight)
    {
        TextRenderer.DrawText(g, text, _subFont,
            new Rectangle(list.Left + Scaled(6), list.Top, list.Width - Scaled(12), rowHeight),
            Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    }

    /// <summary>Usage row: repository name on the left, gross amount right-aligned.</summary>
    private void DrawUsageRow(Graphics g, UsageRepo repo, Rectangle rowRect, bool hovered)
    {
        if (hovered)
        {
            using Brush hoverBrush = new SolidBrush(Color.FromArgb(26, 255, 255, 255));
            Rectangle hoverRect = rowRect;
            hoverRect.Inflate(-2, -1);
            using GraphicsPath path = RoundedRectanglePath(hoverRect, Scaled(6));
            g.FillPath(hoverBrush, path);
        }

        string amount = Money.Format(repo.GrossAmount);
        Size amountSize = TextRenderer.MeasureText(g, amount, _titleFont);
        var amountRect = new Rectangle(rowRect.Right - Scaled(8) - amountSize.Width, rowRect.Top,
            amountSize.Width, rowRect.Height);

        int nameWidth = amountRect.Left - Scaled(10) - (rowRect.Left + Scaled(8));
        var nameRect = new Rectangle(rowRect.Left + Scaled(8), rowRect.Top, Math.Max(0, nameWidth), rowRect.Height);

        DrawClippedText(g, repo.Name, _titleFont, Theme.Text, nameRect, TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, amount, _titleFont, amountRect, Theme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.SingleLine);
    }

    private void DrawFooter(Graphics g)
    {
        int footerTop = ClientSize.Height - Scaled(FooterHeight);
        using (Brush divider = new SolidBrush(Theme.Border))
            g.FillRectangle(divider, Scaled(HPad), footerTop, ClientSize.Width - 2 * Scaled(HPad), 1);

        // Left: last-updated line.
        string updated = _snapshot.FetchedAt == default
            ? "Not updated yet"
            : $"Last updated {_snapshot.FetchedAt.ToLocalTime():HH:mm:ss}";
        TextRenderer.DrawText(g, updated, _footerFont,
            new Rectangle(Scaled(HPad), footerTop, ClientSize.Width / 2, Scaled(FooterHeight)),
            Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

        // Right: subtle error / warning indicator.
        string? status = null;
        Color statusColor = Theme.Amber;
        if (!string.IsNullOrEmpty(_snapshot.Error))
        {
            status = _snapshot.TokenProblem ? "token problem" : "offline / error";
            statusColor = Theme.Red;
        }
        else if (_snapshot.RateLimitWarning)
        {
            status = "rate limit low";
            statusColor = Theme.Amber;
        }

        if (status is not null)
        {
            int dotSize = Scaled(7);
            int rightPad = Scaled(HPad);
            var statusRect = new Rectangle(Scaled(HPad), footerTop, ClientSize.Width - 2 * Scaled(HPad), Scaled(FooterHeight));

            Size statusSize = TextRenderer.MeasureText(g, status, _footerFont);
            int dotX = statusRect.Right - statusSize.Width - dotSize - Scaled(5);
            int dotY = footerTop + (Scaled(FooterHeight) - dotSize) / 2;
            using (Brush dotBrush = new SolidBrush(statusColor))
                g.FillEllipse(dotBrush, dotX, dotY, dotSize, dotSize);

            TextRenderer.DrawText(g, status, _footerFont,
                new Rectangle(dotX - statusSize.Width - 2, footerTop, statusSize.Width + 2, Scaled(FooterHeight)),
                statusColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
        }
    }

    // --- section glyphs (simple vector marks in the section accent) --------------

    private static void DrawSectionGlyph(Graphics g, int section, Rectangle rect, Color color)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using Pen pen = new(color, 1.6f);
        using Brush fill = new SolidBrush(color);

        float x = rect.X, y = rect.Y, w = rect.Width, h = rect.Height;

        switch (section)
        {
            case 0: // Pull requests: a branch (two nodes + connecting line).
            {
                float r = w * 0.16f;
                g.DrawEllipse(pen, x, y, r * 2, r * 2);                       // top node
                g.DrawEllipse(pen, x + w - r * 2, y + h - r * 2, r * 2, r * 2); // bottom node
                g.DrawLine(pen, x + r, y + r * 2, x + r, y + h - r);           // trunk
                g.DrawLine(pen, x + r, y + h * 0.5f, x + w - r * 2, y + h - r); // branch
                break;
            }
            case 1: // Issues: circle with a centre dot.
            {
                g.DrawEllipse(pen, x, y, w, h);
                float dr = w * 0.22f;
                g.FillEllipse(fill, x + (w - dr) / 2, y + (h - dr) / 2, dr, dr);
                break;
            }
            case 2: // Inbox: an envelope.
            {
                var body = new RectangleF(x, y + h * 0.2f, w, h * 0.6f);
                g.DrawRectangle(pen, body.X, body.Y, body.Width, body.Height);
                g.DrawLine(pen, body.Left, body.Top, body.Left + body.Width / 2, body.Top + body.Height * 0.55f);
                g.DrawLine(pen, body.Right, body.Top, body.Left + body.Width / 2, body.Top + body.Height * 0.55f);
                break;
            }
            case 3: // Dependabot: a warning triangle with an exclamation mark.
            {
                var triangle = new PointF[]
                {
                    new(x + w / 2, y),
                    new(x + w, y + h),
                    new(x, y + h),
                };
                g.DrawPolygon(pen, triangle);
                g.FillEllipse(fill, x + w / 2 - w * 0.06f, y + h * 0.42f, w * 0.12f, w * 0.12f);
                g.DrawLine(pen, x + w / 2, y + h * 0.62f, x + w / 2, y + h * 0.82f);
                break;
            }
            case 4: // Usage: a small bar chart (three bars over a baseline).
            {
                float baseY = y + h - 1f;
                g.DrawLine(pen, x, baseY, x + w, baseY);
                g.DrawLine(pen, x + w * 0.22f, baseY, x + w * 0.22f, y + h * 0.55f);
                g.DrawLine(pen, x + w * 0.50f, baseY, x + w * 0.50f, y + h * 0.22f);
                g.DrawLine(pen, x + w * 0.78f, baseY, x + w * 0.78f, y + h * 0.68f);
                break;
            }
        }
    }

    // --- text + shape helpers ----------------------------------------------------

    private static void DrawClippedText(Graphics g, string text, Font font, Color color, Rectangle rect,
        TextFormatFlags extra = TextFormatFlags.NoPrefix)
    {
        if (text.Length == 0) return;
        // Fast path: fits as-is.
        if (TextRenderer.MeasureText(g, text, font).Width <= rect.Width)
        {
            TextRenderer.DrawText(g, text, font, rect, color,
                TextFormatFlags.SingleLine | extra);
            return;
        }

        // Truncate with a single-character ellipsis.
        const string ellipsis = "…";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (TextRenderer.MeasureText(g, text[..mid] + ellipsis, font).Width <= rect.Width)
                lo = mid;
            else
                hi = mid - 1;
        }

        TextRenderer.DrawText(g, lo > 0 ? text[..lo] + ellipsis : ellipsis, font, rect, color,
            TextFormatFlags.SingleLine | extra);
    }

    private static GraphicsPath RoundedRectanglePath(Rectangle r, int radius)
    {
        int d = Math.Max(2, radius * 2);
        if (d > r.Width) d = r.Width;
        if (d > r.Height) d = r.Height;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _mainHeaderFont.Dispose();
            _headerFont.Dispose();
            _titleFont.Dispose();
            _subFont.Dispose();
            _footerFont.Dispose();
        }

        base.Dispose(disposing);
    }

    // --- Win32 -------------------------------------------------------------------

    private const int SpiGetWorkArea = 0x0030;
    private const int MonitorDefaultToNearest = 0x00000002;
    private const int MonitorEffectiveDpi = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(int uiAction, int uiParam, ref RECT pvParam, int fWinIni);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, int flags);

    // The API's dpiX/dpiY out-params are UINT* (4 bytes each), NOT double. Declaring
    // them as double reads 8 bytes and yields garbage (e.g. -1.0), which silently
    // collapsed the scale to 1.0 and clipped all text on high-DPI displays.
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);
}