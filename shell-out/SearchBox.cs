using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace shell_out;

/// <summary>A text box with a hint and a button to clear it. Escape clears it too.</summary>
public sealed class SearchBox : TextBox
{
    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.Register(nameof(Placeholder), typeof(string), typeof(SearchBox), new(""));

    public string Placeholder { get => (string)GetValue(PlaceholderProperty); set => SetValue(PlaceholderProperty, value); }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("ClearButton") is ButtonBase button)
            button.Click += (_, _) => { Clear(); Focus(); };
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Text != "")
        {
            Clear();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
