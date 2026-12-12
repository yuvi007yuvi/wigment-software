using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace MRF.Weighment.Desktop.Behaviors;

/// <summary>
/// Turns a ComboBox into a type-ahead box: the list narrows to the items that contain what is typed, the first item that
/// starts with the typed text is filled in (the rest is selected), and Enter or Tab accepts it.
/// </summary>
public static class AutoSuggest
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(AutoSuggest), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject d) => (bool)d.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject d, bool value) => d.SetValue(IsEnabledProperty, value);

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(State), typeof(AutoSuggest));

    private sealed class State
    {
        public TextBox? Box;
        public bool Busy;
        public bool Deleting;
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox combo)
        {
            return;
        }

        if ((bool)e.NewValue)
        {
            combo.IsEditable = true;
            combo.IsTextSearchEnabled = false;
            combo.StaysOpenOnEdit = true;
            combo.SetValue(StateProperty, new State());
            combo.Loaded += OnLoaded;
            combo.PreviewKeyDown += OnPreviewKeyDown;
            combo.LostKeyboardFocus += OnLostFocus;
        }
        else
        {
            combo.Loaded -= OnLoaded;
            combo.PreviewKeyDown -= OnPreviewKeyDown;
            combo.LostKeyboardFocus -= OnLostFocus;
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        var combo = (ComboBox)sender;
        var state = (State)combo.GetValue(StateProperty);
        if (state.Box is not null)
        {
            return;
        }

        combo.ApplyTemplate();
        if (combo.Template.FindName("PART_EditableTextBox", combo) is TextBox box)
        {
            state.Box = box;
            box.TextChanged += (_, _) => OnTextChanged(combo, state);
        }
    }

    private static string TextOf(ComboBox combo, object item)
    {
        var path = combo.DisplayMemberPath;
        if (!string.IsNullOrEmpty(path))
        {
            var prop = TypeDescriptor.GetProperties(item)[path];
            if (prop?.GetValue(item) is { } v)
            {
                return Convert.ToString(v, CultureInfo.CurrentCulture) ?? string.Empty;
            }
        }

        return item.ToString() ?? string.Empty;
    }

    private static void OnTextChanged(ComboBox combo, State state)
    {
        if (state.Busy || state.Box is null || !state.Box.IsKeyboardFocusWithin)
        {
            return;
        }

        var typed = state.Box.Text;
        var view = CollectionViewSource.GetDefaultView(combo.ItemsSource);
        if (view is null)
        {
            return;
        }

        state.Busy = true;
        try
        {
            view.Filter = string.IsNullOrWhiteSpace(typed)
                ? null
                : item => TextOf(combo, item).Contains(typed.Trim(), StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(typed))
            {
                return;
            }

            combo.IsDropDownOpen = true;

            // Fill in the first item that starts with what was typed (not while deleting).
            if (!state.Deleting)
            {
                foreach (var item in view)
                {
                    var text = TextOf(combo, item);
                    if (text.StartsWith(typed, StringComparison.OrdinalIgnoreCase) && text.Length > typed.Length)
                    {
                        state.Box.Text = typed + text[typed.Length..];
                        state.Box.Select(typed.Length, text.Length - typed.Length);
                        break;
                    }
                }
            }
        }
        finally
        {
            state.Busy = false;
        }
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var combo = (ComboBox)sender;
        var state = (State)combo.GetValue(StateProperty);
        state.Deleting = e.Key is Key.Back or Key.Delete;

        if (e.Key is Key.Enter or Key.Tab && state.Box is not null && !string.IsNullOrWhiteSpace(state.Box.Text))
        {
            // Enter chooses the highlighted list entry, else the item that matches the text.
            var chosen = combo.IsDropDownOpen && combo.SelectedItem is not null && combo.Items.Contains(combo.SelectedItem) && combo.SelectedIndex >= 0
                ? combo.SelectedItem
                : FindMatch(combo, state.Box.Text);
            if (chosen is not null)
            {
                Commit(combo, state, chosen);
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    combo.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                }
            }
        }
    }

    private static object? FindMatch(ComboBox combo, string typed)
    {
        typed = typed.Trim();
        var view = CollectionViewSource.GetDefaultView(combo.ItemsSource);
        if (view is null)
        {
            return null;
        }

        object? first = null;
        foreach (var item in view)
        {
            var text = TextOf(combo, item);
            if (string.Equals(text, typed, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }

            if (first is null && text.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            {
                first = item;
            }
        }

        // Fall back to the only item that contains the text.
        first ??= view.Cast<object>().Count() == 1 ? view.Cast<object>().First() : null;
        return first;
    }

    private static void Commit(ComboBox combo, State state, object item)
    {
        state.Busy = true;
        try
        {
            var view = CollectionViewSource.GetDefaultView(combo.ItemsSource);
            if (view is not null)
            {
                view.Filter = null;
            }

            combo.SelectedItem = item;
            combo.IsDropDownOpen = false;
            if (state.Box is not null)
            {
                state.Box.Text = TextOf(combo, item);
                state.Box.CaretIndex = state.Box.Text.Length;
            }
        }
        finally
        {
            state.Busy = false;
        }
    }

    private static void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        var combo = (ComboBox)sender;
        var state = (State)combo.GetValue(StateProperty);
        if (state.Box is null || combo.IsKeyboardFocusWithin)
        {
            return;
        }

        var view = CollectionViewSource.GetDefaultView(combo.ItemsSource);
        if (view is not null && view.Filter is not null)
        {
            view.Filter = null;
        }

        var text = state.Box.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (BindingOperations.GetBindingExpression(combo, ComboBox.TextProperty) is null)
            {
                combo.SelectedItem = null;
            }

            return;
        }

        if (combo.SelectedItem is not null && string.Equals(TextOf(combo, combo.SelectedItem), text.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var match = FindMatch(combo, text);
        if (match is not null)
        {
            Commit(combo, state, match);
        }
        else if (BindingOperations.GetBindingExpression(combo, ComboBox.TextProperty) is null)
        {
            // Not in the list: put back what was selected rather than leave unchosen text behind.
            state.Busy = true;
            state.Box.Text = combo.SelectedItem is null ? string.Empty : TextOf(combo, combo.SelectedItem);
            state.Busy = false;
        }
    }
}
