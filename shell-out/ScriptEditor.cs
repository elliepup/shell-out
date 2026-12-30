using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Xml;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using ICSharpCode.AvalonEdit.Indentation;
using ICSharpCode.AvalonEdit.Rendering;

namespace shell_out;

/// <summary>A text box for PowerShell, in the app's colors.</summary>
public sealed class ScriptEditor : TextEditor
{
    private static readonly IHighlightingDefinition PowerShell = LoadHighlighting();

    public ScriptEditor()
    {
        FontFamily = new("Cascadia Mono, Consolas");
        FontSize = 13;
        Padding = new(0, 8, 0, 8);
        Background = Brushes.Transparent; // The frame around it has the color.
        SetResourceReference(ForegroundProperty, "Text");
        SetResourceReference(LineNumbersForegroundProperty, "TextTertiary");
        SyntaxHighlighting = PowerShell;

        ShowLineNumbers = true;
        foreach (var margin in TextArea.LeftMargins.ToArray())
            if (margin is Line) TextArea.LeftMargins.Remove(margin);
            else if (margin is LineNumberMargin numbers) numbers.Margin = new(12, 0, 14, 0);

        Options.ConvertTabsToSpaces = true;
        Options.HighlightCurrentLine = true;
        Options.AllowScrollBelowDocument = true; // Or the scroll bar would cover the last line.
        Options.EnableHyperlinks = Options.EnableEmailHyperlinks = false;
        TextArea.TextView.SetResourceReference(TextView.CurrentLineBackgroundProperty, "Hover");
        TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        TextArea.SetResourceReference(TextArea.SelectionBrushProperty, "CodeSelection");
        TextArea.SelectionForeground = null;
        TextArea.SelectionBorder = null;
        TextArea.SelectionCornerRadius = 2;

        TextArea.IndentationStrategy = new Indentation();
        TextArea.TextEntered += (_, e) => { if (e.Text == "}") AlignClosingBrace(); };
    }

    public void GoToLine(int line)
    {
        if (line < 1 || line > Document.LineCount) return;
        ScrollToLine(line);
        CaretOffset = Document.GetLineByNumber(line).EndOffset;
        Focus();
    }

    /// <summary>Moves a brace typed on its own line back a level, to match how the block began.</summary>
    private void AlignClosingBrace()
    {
        var line = Document.GetLineByOffset(CaretOffset);
        var text = Document.GetText(line);
        if (text.Trim() == "}" && text.StartsWith("    ")) Document.Remove(line.Offset, 4);
    }

    private static IHighlightingDefinition LoadHighlighting()
    {
        using var stream = typeof(ScriptEditor).Assembly.GetManifestResourceStream("PowerShell.xshd")!;
        using var reader = XmlReader.Create(stream);
        var definition = HighlightingLoader.Load(reader, HighlightingManager.Instance);
        foreach (var color in definition.NamedHighlightingColors) color.Foreground = new ThemeBrush("Code" + color.Name);
        return definition;
    }

    /// <summary>Looks its color up each time, so it's right in any theme.</summary>
    private sealed class ThemeBrush(string key) : HighlightingBrush
    {
        public override Brush? GetBrush(ITextRunConstructionContext context) => context?.TextView.TryFindResource(key) as Brush;
    }

    /// <summary>Starts a line level with the one above, or a level in after an opening bracket.</summary>
    private sealed class Indentation : DefaultIndentationStrategy
    {
        public override void IndentLine(TextDocument document, DocumentLine line)
        {
            base.IndentLine(document, line);
            if (line.PreviousLine is { } above && document.GetText(above).TrimEnd() is [.., '{' or '(']
                && !document.GetText(line).TrimStart().StartsWith('}'))
                document.Insert(line.Offset + TextUtilities.GetLeadingWhitespace(document, line).Length, "    ");
        }
    }
}
