using Avalonia;
using Avalonia.Controls;

namespace AgentFactory.App.Controls;

/// <summary>A handoff or report read at full size, in its own resizable window next to the factory.</summary>
public sealed class MarkdownWindow : Window
{
    public MarkdownWindow(string title, string markdown)
    {
        Title = title;
        Width = 860;
        Height = 760;
        MinWidth = 420;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Icon = (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Icon;
        Content = new ScrollViewer
        {
            Padding = new Thickness(28, 20),
            Content = new MarkdownView { Markdown = markdown, FontSize = 14, MaxWidth = 980 },
        };
    }
}
