using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AcmeDeck.Infrastructure;

/// <summary>
/// Filter for the lists: every word typed must appear in one of the fields,
/// ignoring case. "s02 ws_gastro" finds a site whose name contains ws_gastro
/// and whose host names contain s02.
/// </summary>
public static class TextFilter
{
    public static bool Matches(string? filter, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }
        return filter.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(term => fields.Any(f => f?.Contains(term, StringComparison.OrdinalIgnoreCase) == true));
    }

    /// <summary>Escape clears a filter box.</summary>
    public static readonly DependencyProperty ClearOnEscapeProperty = DependencyProperty.RegisterAttached(
        "ClearOnEscape", typeof(bool), typeof(TextFilter), new PropertyMetadata(false, OnClearOnEscapeChanged));

    public static bool GetClearOnEscape(DependencyObject d) => (bool)d.GetValue(ClearOnEscapeProperty);
    public static void SetClearOnEscape(DependencyObject d, bool value) => d.SetValue(ClearOnEscapeProperty, value);

    private static void OnClearOnEscapeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox box)
        {
            return;
        }
        box.PreviewKeyDown -= OnKeyDown;
        if ((bool)e.NewValue)
        {
            box.PreviewKeyDown += OnKeyDown;
        }
    }

    private static void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && sender is TextBox { Text.Length: > 0 } box)
        {
            box.Clear();
            e.Handled = true;
        }
    }
}
