using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OrionStore.Models;

namespace OrionStore.Controls;

public sealed partial class AppCard : UserControl
{
    public static readonly DependencyProperty AppProperty =
        DependencyProperty.Register(
            nameof(App),
            typeof(AppItem),
            typeof(AppCard),
            new PropertyMetadata(null, OnAppChanged));

    public static readonly DependencyProperty IsHighlightedProperty =
        DependencyProperty.Register(
            nameof(IsHighlighted),
            typeof(bool),
            typeof(AppCard),
            new PropertyMetadata(false, OnHighlightedChanged));

    public AppItem? App
    {
        get => (AppItem?)GetValue(AppProperty);
        set => SetValue(AppProperty, value);
    }

    public bool IsHighlighted
    {
        get => (bool)GetValue(IsHighlightedProperty);
        set => SetValue(IsHighlightedProperty, value);
    }

    public string SizeLabel =>
        App == null || string.IsNullOrWhiteSpace(App.Size) ? string.Empty : $"· {App.Size}";

    public AppCard()
    {
        InitializeComponent();
    }

    private static void OnAppChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AppCard card)
            card.Bindings.Update();
    }

    private static void OnHighlightedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AppCard card)
            card.ApplyRestBorder();
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        VisualStateManager.GoToState(this, "PointerOver", true);
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        VisualStateManager.GoToState(this, "Normal", true);
        ApplyRestBorder();
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        VisualStateManager.GoToState(this, "Pressed", true);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        VisualStateManager.GoToState(this, "PointerOver", true);
    }

    private void ApplyRestBorder()
    {
        VisualStateManager.GoToState(this, IsHighlighted ? "Highlighted" : "Standard", true);
    }
}
