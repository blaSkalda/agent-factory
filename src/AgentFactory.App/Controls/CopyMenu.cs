using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;

namespace AgentFactory.App.Controls;

/// <summary>
/// The right-click menu of every <see cref="SelectableTextBlock"/> in the app (owner, 2026-12-14: "potřebujeme, aby se
/// všechny výstupy daly kopírovat"): "Kopírovat výběr" when text is selected, otherwise "Kopírovat vše", and
/// "Vybrat vše". Set in code on Loaded because Fluent's own (English, copy-only) flyout won over a style setter.
/// </summary>
public static class CopyMenu
{
    private static readonly MenuFlyout Shared = Build();

    /// <summary>Called once at startup; from then on every selectable text, in XAML or built in code, gets the menu.</summary>
    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        Control.LoadedEvent.AddClassHandler<SelectableTextBlock>((block, _) => block.ContextFlyout = Shared);
        // A selection is kept by offset: when a status line is replaced, the old offsets would highlight part of the new text.
        TextBlock.TextProperty.Changed.AddClassHandler<SelectableTextBlock>((block, _) => block.ClearSelection());
    }

    private static bool _registered;

    private static MenuFlyout Build()
    {
        var copy = new MenuItem { InputGesture = new KeyGesture(Key.C, KeyModifiers.Control) };
        var selectAll = new MenuItem { Header = "Vybrat vše", InputGesture = new KeyGesture(Key.A, KeyModifiers.Control) };
        // Inside a markdown view a block is one paragraph, so "everything" needs its own item.
        var copyDocument = new MenuItem { Header = "Kopírovat celý text" };
        var flyout = new MenuFlyout { Items = { copy, copyDocument, selectAll } };

        flyout.Opening += (_, _) =>
        {
            var block = flyout.Target as SelectableTextBlock;
            var document = block?.FindAncestorOfType<MarkdownView>();
            copyDocument.IsVisible = document is not null;
            var whole = document is not null ? "Kopírovat odstavec" : "Kopírovat vše";
            copy.Header = string.IsNullOrEmpty(block?.SelectedText) ? whole : "Kopírovat výběr";
            copy.IsEnabled = TextOf(block).Length > 0;
        };
        copy.Click += async (_, _) =>
        {
            if (flyout.Target is not SelectableTextBlock block) return;
            var text = string.IsNullOrEmpty(block.SelectedText) ? TextOf(block) : block.SelectedText;
            if (text.Length > 0 && TopLevel.GetTopLevel(block)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        };
        copyDocument.Click += async (_, _) =>
        {
            if ((flyout.Target as SelectableTextBlock)?.FindAncestorOfType<MarkdownView>() is { } document) await document.CopyAllAsync();
        };
        selectAll.Click += (_, _) => (flyout.Target as SelectableTextBlock)?.SelectAll();
        return flyout;
    }

    /// <summary>The whole text, also for a block built from inlines (the markdown view).</summary>
    internal static string TextOf(SelectableTextBlock? block) => block?.Text ?? block?.Inlines?.Text ?? "";
}
