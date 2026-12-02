using System.Reflection;
using Recto.Pdf;
using Recto.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Recto;

/// <summary>The settings page a window shows in place of its content, like the one in Windows apps.</summary>
public sealed partial class SettingsPage : UserControl
{
    // In the order the options are listed.
    private static readonly (AppTheme Theme, string Name)[] Themes =
    [
        (AppTheme.Light, Strings.Get("ThemeLight")), (AppTheme.Dark, Strings.Get("ThemeDark")), (AppTheme.System, Strings.Get("UseSystemSetting")),
    ];

    /// <summary>Following Windows ("" in the preferences), then the languages Recto has, each named in itself.</summary>
    private static readonly (string Tag, string Name)[] LanguageChoices = [("", Strings.Get("UseSystemSetting")), .. Languages.Available];

    private static readonly (MiddleButtonBehavior Behavior, string Name)[] MiddleButtonChoices =
    [
        (MiddleButtonBehavior.Scroll, Strings.Get("MiddleButtonScroll")), (MiddleButtonBehavior.Drag, Strings.Get("MiddleButtonDrag")),
    ];

    /// <summary>Set while showing the current preferences, so that doesn't count as the user changing them.</summary>
    private bool _refreshing;

    public SettingsPage()
    {
        InitializeComponent();
        foreach (var (_, name) in Themes) ThemeOptions.Items.Add(name);
        foreach (var (_, name) in LanguageChoices) LanguageBox.Items.Add(name);
        foreach (var (_, name) in MiddleButtonChoices) MiddleButtonBox.Items.Add(name);
        var assembly = typeof(SettingsPage).Assembly;
        VersionText.Text = Strings.Format("Version", assembly.GetName().Version?.ToString(3) ?? "1.1.0");
        AboutCard.Description = assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright.Replace("(c)", "©") ?? "";
        if (PdfiumInfo.Current is { } pdfium)
        {
            PdfiumVersionText.Text = pdfium.DisplayVersion;
            PdfiumCard.Description = pdfium.Details ?? Strings.Get("PdfiumDescription");
        }
        else
        {
            PdfiumCard.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Shows the current preferences, which another window may have changed, from the top.</summary>
    public void Refresh()
    {
        var prefs = AppState.Preferences;
        _refreshing = true;
        ThemeOptions.SelectedIndex = Array.FindIndex(Themes, t => t.Theme == prefs.Theme);
        LanguageBox.SelectedIndex = Array.FindIndex(LanguageChoices, l => l.Tag == Languages.Normalize(prefs.Language));
        CornersToggle.IsOn = prefs.RoundedPageCorners;
        MiddleButtonBox.SelectedIndex = Array.FindIndex(MiddleButtonChoices, m => m.Behavior == prefs.MiddleButton);
        HyphenatedToggle.IsOn = prefs.SearchJoinHyphenated;
        QuotesToggle.IsOn = prefs.SearchAnyQuote;
        DashesToggle.IsOn = prefs.SearchAnyDash;
        RecentToggle.IsOn = prefs.RememberRecent;
        _refreshing = false;
        UpdateThemeValue();
        UpdateLanguageRestart();
        Scroller.ChangeView(null, 0, null, true);
    }

    private void UpdateThemeValue() => ThemeValue.Text = ThemeOptions.SelectedIndex >= 0 ? Themes[ThemeOptions.SelectedIndex].Name : "";

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateThemeValue();
        if (_refreshing || ThemeOptions.SelectedIndex < 0) return;
        AppState.Preferences.Theme = Themes[ThemeOptions.SelectedIndex].Theme;
        AppState.Save();
        App.ApplyTheme();
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateLanguageRestart();
        if (_refreshing || LanguageBox.SelectedIndex < 0) return;
        string tag = LanguageChoices[LanguageBox.SelectedIndex].Tag;
        AppState.Preferences.Language = tag.Length > 0 ? tag : null;
        AppState.Save();
    }

    /// <summary>Says when the language chosen isn't the one showing, which Recto switches to only when it restarts.</summary>
    private void UpdateLanguageRestart()
    {
        bool open = LanguageBox.SelectedIndex >= 0 && Languages.NeedsRestart(LanguageChoices[LanguageBox.SelectedIndex].Tag);
        LanguageRestartBar.IsOpen = open;
        // A closed InfoBar is still Visible at zero height, so the StackPanel would space around it twice
        LanguageRestartBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnRestart(object sender, RoutedEventArgs e) => await App.RestartAsync();

    private void OnCornersToggled(object sender, RoutedEventArgs e)
    {
        if (_refreshing) return;
        AppState.Preferences.RoundedPageCorners = CornersToggle.IsOn;
        AppState.Save();
        App.ApplyPageCorners();
    }

    private void OnMiddleButtonChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || MiddleButtonBox.SelectedIndex < 0) return;
        AppState.Preferences.MiddleButton = MiddleButtonChoices[MiddleButtonBox.SelectedIndex].Behavior;
        AppState.Save();
    }

    private void OnHyphenatedToggled(object sender, RoutedEventArgs e)
    {
        if (_refreshing) return;
        AppState.Preferences.SearchJoinHyphenated = HyphenatedToggle.IsOn;
        AppState.Save();
    }

    private void OnQuotesToggled(object sender, RoutedEventArgs e)
    {
        if (_refreshing) return;
        AppState.Preferences.SearchAnyQuote = QuotesToggle.IsOn;
        AppState.Save();
    }

    private void OnDashesToggled(object sender, RoutedEventArgs e)
    {
        if (_refreshing) return;
        AppState.Preferences.SearchAnyDash = DashesToggle.IsOn;
        AppState.Save();
    }

    private void OnRecentToggled(object sender, RoutedEventArgs e)
    {
        if (!_refreshing) AppState.SetRememberRecent(RecentToggle.IsOn);
    }
}
