namespace KrakenSaten.GitHubTray;

/// <summary>
/// A hidden zero-size top-level window that serves as the marshalling target
/// (BeginInvoke) for background threads: polling runs on a task-pool thread and
/// every UI update is posted here onto the UI thread.
/// </summary>
public sealed class UiMarshalWindow : Control
{
    /// <summary>Destroys the underlying window handle during shutdown.</summary>
    public void DisposeWindow() => DestroyHandle();

    public UiMarshalWindow()
    {
        // Never shown; a zero-size top-level control whose Handle access forces
        // creation on the UI thread, making BeginInvoke available.
        Visible = false;
        Size = Size.Empty;
        _ = Handle;
    }
}