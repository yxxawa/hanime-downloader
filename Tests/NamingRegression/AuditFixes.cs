using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Hanime1Downloader.CSharp.Views;

internal static partial class Program
{
    private static void CheckMultiSelectAuditFixes()
    {
        var groups = new List<MultiSelectDialog.OptionGroup>
        {
            new()
            {
                Title = "分组 A",
                Options =
                [
                    new MultiSelectDialog.OptionItem { Label = "校园", SearchKey = "校園" },
                    new MultiSelectDialog.OptionItem { Label = "纯爱", SearchKey = "純愛" }
                ]
            },
            new()
            {
                Title = "分组 B",
                Options =
                [
                    new MultiSelectDialog.OptionItem { Label = "校园", SearchKey = "校園" },
                    new MultiSelectDialog.OptionItem { Label = "恋爱", SearchKey = "戀愛" }
                ]
            }
        };

        var dialog = new MultiSelectDialog("选择标签", "测试", groups, Array.Empty<string>());
        try
        {
            typeof(MultiSelectDialog).GetMethod("RenderGroups", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dialog, null);
            var summary = (TextBlock)dialog.FindName("SelectionSummaryText");
            Check(summary.Text.Contains("结果 3 项", StringComparison.Ordinal),
                "MultiSelectDialog deduplicates cross-group duplicate tags in visible count");

            var map = (Dictionary<string, List<CheckBox>>)typeof(MultiSelectDialog)
                .GetField("_checkBoxesByKey", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(dialog)!;
            Check(map["校園"].Count == 2, "MultiSelectDialog tracks all CheckBox instances for duplicate tag keys");

            map["校園"][0].IsChecked = true;
            Check(map["校園"][1].IsChecked == true && dialog.SelectedKeys.Count == 1,
                "checking one duplicate tag checkbox synchronizes its sibling in another group");

            map["校園"][1].IsChecked = false;
            Check(map["校園"][0].IsChecked == false && dialog.SelectedKeys.Count == 0,
                "unchecking sibling duplicate tag checkbox synchronizes back");
        }
        finally
        {
            dialog.Close();
        }

        // UpdateDialog "不再提示" & IgnoredStartupUpdateVersion preservation across SettingsDialog.
        var updateDialog = new UpdateDialog(new Version(5, 1, 4), "5.1.5");
        try
        {
            typeof(UpdateDialog).GetMethod("DontRemindButton_OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(updateDialog, [updateDialog, new RoutedEventArgs()]);
            Check(updateDialog.DontRemindForCurrentVersion && !updateDialog.OpenDownloadRequested,
                "UpdateDialog bottom-left '不再提示' marks current version ignored without opening download");
        }
        finally
        {
            updateDialog.Close();
        }

        var settingsWithIgnore = new Hanime1Downloader.CSharp.Models.AppSettings { IgnoredStartupUpdateVersion = "5.1.4" };
        var settingsDialog = new SettingsDialog(settingsWithIgnore);
        try
        {
            Check(settingsDialog.Settings.IgnoredStartupUpdateVersion == "5.1.4",
                "SettingsDialog preserves IgnoredStartupUpdateVersion when cloning settings");
        }
        finally
        {
            settingsDialog.Close();
        }
    }
}
