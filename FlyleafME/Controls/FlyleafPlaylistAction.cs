namespace Flyleaf.Controls.WPF;

public enum FlyleafPlaylistAction { Add, AddUrl, AddInputs, Save, SaveAs, Export, New, AddFolder, Open, OpenUrl, OpenFolder, OpenInputs }
public sealed class FlyleafPlaylistActionEventArgs(FlyleafPlaylistAction action, IReadOnlyList<string>? inputs = null) : EventArgs
{
    public FlyleafPlaylistAction Action { get; } = action;
    public IReadOnlyList<string> Inputs { get; } = inputs ?? [];
    /// <summary>The queue control that received a file drop, when applicable.</summary>
    public System.Windows.FrameworkElement? FileDropTarget { get; internal init; }
    /// <summary>The queue source to insert dropped inputs before. A null value appends.</summary>
    public FlyleafQueueSource? InsertBefore { get; internal init; }
}
