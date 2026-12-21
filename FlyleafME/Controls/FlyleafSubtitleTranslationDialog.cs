using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FlyleafLib.MediaPlayer;
using FlyleafLib.Plugins;

namespace Flyleaf.Controls.WPF;

internal sealed class FlyleafSubtitleTranslationDialog : FlyleafModalDialog
{
    readonly TranslatedSubtitles translation;
    readonly ComboBox source, target;
    readonly SubtitleTranslationLanguage[] allTargets, preferredTargets;
    readonly CheckBox showAll = new() { Content = "Show all target languages", Margin = new Thickness(0, 0, 0, 10) };
    readonly Button start;
    readonly bool forExport;
    readonly TextBlock status = FlyleafPanelUI.Text("", secondary: true);
    readonly TextBlock error = FlyleafPanelUI.ValidationMessage();

    internal string? SourceLanguage => source.SelectedValue as string;
    internal string? TargetLanguage => target.SelectedValue as string;

    internal FlyleafSubtitleTranslationDialog(Player player, FlyleafAppearanceOptions? appearance, bool forExport)
        : base(forExport ? "Export translated subtitles" : "Translate subtitles")
    {
        this.forExport = forExport;
        start = FlyleafPanelUI.Button(forExport ? "Choose file…" : "Translate");
        translation = player.Subtitles.Translation;
        if (appearance == null)
            FlyleafThemeManager.Apply(Resources, FlyleafTheme.System);
        else
            FlyleafThemeManager.Apply(Resources, appearance.Theme, appearance.Accent, appearance.CustomAccentColor);

        var supported = translation.Languages.ToDictionary(language => language.Code, StringComparer.OrdinalIgnoreCase);
        preferredTargets = player.Config.Subtitles.Languages
            .Select(language => supported.GetValueOrDefault(language.Culture?.TwoLetterISOLanguageName ?? ""))
            .OfType<SubtitleTranslationLanguage>()
            .DistinctBy(language => language.Code, StringComparer.OrdinalIgnoreCase).ToArray();
        allTargets = preferredTargets.Concat(translation.Languages)
            .DistinctBy(language => language.Code, StringComparer.OrdinalIgnoreCase).ToArray();

        var body = new StackPanel { Width = 340, Margin = new Thickness(18) };
        source = AddLanguage(body, "Source language");
        source.ItemsSource = translation.Languages;
        string? selectedSource = forExport ? translation.SuggestedSourceLanguage : translation.SourceLanguage ?? translation.SuggestedSourceLanguage;
        source.SelectedValue = supported.GetValueOrDefault(selectedSource ?? "en")?.Code
            ?? supported.GetValueOrDefault("en")?.Code;
        target = AddLanguage(body, "Target language");
        string? activeTarget = forExport ? translation.SuggestedTargetLanguage : translation.TargetLanguage ?? translation.SuggestedTargetLanguage;
        showAll.IsChecked = activeTarget != null && !preferredTargets.Any(language => language.Code == activeTarget);
        showAll.SetResourceReference(StyleProperty, "FlyleafME.CheckBoxStyle");
        body.Children.Add(showAll);
        RefreshTargets(activeTarget);

        var download = new FlyleafTranslationModelDownload(translation);
        body.Children.Add(download);
        body.Children.Add(status);
        body.Children.Add(error);
        error.Text = forExport ? "" : translation.Error ?? "";

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var close = FlyleafPanelUI.Button("Close");
        close.IsCancel = true;
        close.Margin = new Thickness(8, 0, 0, 0);
        start.IsDefault = true;
        start.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(start);
        actions.Children.Add(close);
        body.Children.Add(actions);
        Body.Content = body;

        source.SelectionChanged += (_, _) => RefreshTargets(TargetLanguage);
        target.SelectionChanged += (_, _) => UpdateActions();
        showAll.Checked += (_, _) => RefreshTargets(TargetLanguage);
        showAll.Unchecked += (_, _) => RefreshTargets(TargetLanguage);
        download.StatusChanged += UpdateActions;
        start.Click += (_, _) => DialogResult = true;
        Closed += (_, _) => download.Cancel();
        UpdateActions();
    }

    static ComboBox AddLanguage(Panel panel, string label)
    {
        panel.Children.Add(FlyleafPanelUI.Text(label));
        var choice = new ComboBox
        {
            SelectedValuePath = nameof(SubtitleTranslationLanguage.Code),
            DisplayMemberPath = nameof(SubtitleTranslationLanguage.Name),
            Margin = new Thickness(0, 4, 0, 8),
            MaxDropDownHeight = 340
        };
        choice.SetResourceReference(StyleProperty, "FlyleafME.ComboBoxStyle");
        AutomationProperties.SetName(choice, label);
        panel.Children.Add(choice);
        return choice;
    }

    void RefreshTargets(string? selected)
    {
        string? from = SourceLanguage;
        var preferred = preferredTargets.Where(language => language.Code != from).ToArray();
        var all = allTargets.Where(language => language.Code != from).ToArray();
        showAll.Visibility = preferred.Length > 0 && preferred.Length < all.Length ? Visibility.Visible : Visibility.Collapsed;
        var choices = preferred.Length != 0 && showAll.IsChecked != true ? preferred : all;
        target.ItemsSource = choices;

        string? defaultTarget = preferred.FirstOrDefault()?.Code;
        if (defaultTarget == null)
        {
            string uiLanguage = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            defaultTarget = choices.FirstOrDefault(language => language.Code == uiLanguage)?.Code;
        }
        target.SelectedValue = choices.Any(language => language.Code == selected) ? selected : defaultTarget;
        UpdateActions();
    }

    void UpdateActions()
    {
        bool installed = translation.IsModelAvailable;
        bool available = forExport ? translation.CanExport : translation.CanTranslate;
        start.IsEnabled = installed && available && !translation.IsExporting &&
            SourceLanguage != null && TargetLanguage != null && SourceLanguage != TargetLanguage;
        status.Text = forExport
            ? !available ? "Open a text subtitle track from a file or seekable web video."
                : translation.IsSelected ? "Playback translation pauses during export." : ""
            : available ? "" : "Open a text subtitle track or start generated captions.";
        status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
