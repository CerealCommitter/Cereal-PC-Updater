using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ComputerUpdater;

internal sealed record UserAgreement(int Version, DateTime AcceptedUtc)
{
    // Raise this when the terms change so everyone is asked again.
    internal const int Current = 1;
    internal static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ComputerUpdater", "agreement.json");

    internal static bool Accepted(string path)
    {
        try { return File.Exists(path) && JsonSerializer.Deserialize<UserAgreement>(File.ReadAllText(path))?.Version == Current; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    internal static void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new UserAgreement(Current, DateTime.UtcNow)));
            File.Move(temp, path, true);
        }
        finally
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

public partial class MainWindow
{
    const string AgreementTitle = "Before you use Cereal PC Updater";

    // Returns false when the user declines. Nothing may scan or update before this returns true.
    bool ConfirmAgreement(string path)
    {
        if (UserAgreement.Accepted(path)) return true;
        // Nothing is running yet, so replace the default scanning text behind the prompt.
        Stamp.Text = "Waiting for your agreement";
        Status("Welcome to Cereal PC Updater", "Nothing is scanned until you agree.", "Waiting…", true);
        Progress.Visibility = Visibility.Collapsed;
        Empty.Text = "";
        var panel = new StackPanel();
        panel.Children.Add(PanelText("This app can install and change software, Windows updates, drivers and firmware. Updates can fail or cause problems, so back up your data first."));
        panel.Children.Add(PanelText("By using this app, you accept that you are solely responsible for anything it does or changes on your PC. This includes data loss and software, operating system or hardware corruption or damage."));
        panel.Children.Add(PanelText("The app is provided “as is”, without warranty of any kind. To the maximum extent permitted by law, CerealCommitter and contributors are not liable for any claim, damage or loss arising from its use."));
        var agree = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "I have read this and agree that I am solely responsible for my use of this app and its results.",
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold,
                Foreground = ColorOf("#19233B")
            },
            Margin = new Thickness(0, 10, 8, 4)
        };
        // Focus starts on the checkbox, so let screen readers announce the terms with it.
        System.Windows.Automation.AutomationProperties.SetHelpText(agree, string.Join(" ", panel.Children.OfType<TextBlock>().Select(x => x.Text)));
        agree.Loaded += (_, _) => agree.Focus();
        bool accepted = Dialog(AgreementTitle, panel, "Agree and continue", configure: button =>
        {
            button.IsEnabled = false;
            // Checked also fires for assistive technology, which toggles without a click.
            agree.Checked += (_, _) => button.IsEnabled = true;
            agree.Unchecked += (_, _) => button.IsEnabled = false;
        }, alternate: Btn("View license", () => Open("https://github.com/CerealCommitter/Cereal-PC-Updater/blob/main/LICENSE")), cancelLabel: "Exit", consent: agree);
        if (!accepted || agree.IsChecked != true) return false;
        try { UserAgreement.Save(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Note("Couldn’t save your agreement. You’ll be asked again next time. • " + ex.Message, true); }
        return true;
    }
}
