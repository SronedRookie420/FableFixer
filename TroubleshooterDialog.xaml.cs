using System.Windows;

namespace FableFixer;

/// <summary>
/// Modal dialog providing Fable III GFWL / online co-op error fixes, community credits,
/// and TTT's Donate & More Apps links.
/// </summary>
public partial class TroubleshooterDialog : Window
{
    private const string MicrosoftAppPasswordUrl = "https://account.live.com/proofs/manage/additional";

    private readonly LogService? _log;

    public TroubleshooterDialog(LogService? log = null)
    {
        InitializeComponent();
        _log = log;

        AppUiHelper.ApplyWindowIcon(this);
        TxtVersionMeta.Text = $"{AppMetadata.AppName} v{AppMetadata.Version}  •  Created by {AppMetadata.Author}";

        bool hasDonate = AppMetadata.IsConfiguredUrl(AppMetadata.DonateUrl);
        bool hasMoreApps = AppMetadata.IsConfiguredUrl(AppMetadata.MoreAppsUrl);

        if (hasDonate && hasMoreApps)
        {
            TxtLinksNote.Text = $"Support {AppMetadata.Author} or check out more preservation tools using the buttons above.";
        }
        else
        {
            TxtLinksNote.Text =
                $"Note: Creator link slots (Donate / More Apps) can be set anytime in AppModels.cs before publishing.";
        }
    }

    private void BtnOpenMicrosoftAppPassword_Click(object sender, RoutedEventArgs e)
    {
        ShellHelper.OpenUrl(MicrosoftAppPasswordUrl, _log);
    }

    private void BtnOpenSteamGuide_Click(object sender, RoutedEventArgs e)
    {
        ShellHelper.OpenUrl(AppMetadata.SteamGuideUrl, _log);
    }

    private void BtnOpenPcGamingWiki_Click(object sender, RoutedEventArgs e)
    {
        ShellHelper.OpenUrl(AppMetadata.PcGamingWikiGfwlUrl, _log);
    }

    private void BtnDonate_Click(object sender, RoutedEventArgs e)
    {
        AppUiHelper.OpenCreatorLink(this, AppMetadata.DonateUrl, "Donate", _log);
    }

    private void BtnMoreApps_Click(object sender, RoutedEventArgs e)
    {
        AppUiHelper.OpenCreatorLink(this, AppMetadata.MoreAppsUrl, "More Apps", _log);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}