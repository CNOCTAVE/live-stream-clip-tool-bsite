// Copyright (c) 2026 cnoctave.top
// SPDX-License-Identifier: GPL-3.0-or-later
// This file is part of LiveStreamClipTool; see LICENSE for the full license text.

using System.Collections.ObjectModel;
using LiveStreamClipTool.Dialogs;
using LiveStreamClipTool.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace LiveStreamClipTool.Views;

public sealed partial class BlacklistPage : Page
{
    public ObservableCollection<BlacklistRow> Rows { get; } = new();

    public BlacklistPage()
    {
        InitializeComponent();
        LoadData();
    }

    private void LoadData()
    {
        Rows.Clear();
        foreach (var entry in AppServices.Blacklist.GetAll())
        {
            Rows.Add(new BlacklistRow
            {
                Id = entry.Id,
                Uid = entry.Uid,
                Nickname = entry.Nickname,
                RoomId = entry.RoomId,
                Reason = entry.Reason,
                CreatedText = entry.CreatedAt.ToString("yyyy-MM-dd HH:mm")
            });
        }
    }

    private async void AddButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AddBlacklistDialog { XamlRoot = XamlRoot };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary || dialog.Probe is null)
        {
            return;
        }

        var probe = dialog.Probe;
        AppServices.Blacklist.Add(probe.Uid, probe.Nickname, probe.RoomId, dialog.Reason);
        ShowInfo($"已将主播「{probe.Nickname}」加入黑名单", InfoBarSeverity.Success);
        LoadData();
    }

    private async void DeleteRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BlacklistRow row })
        {
            return;
        }
        if (!await ConfirmAsync("移出黑名单",
                $"确定将主播「{row.Nickname}」移出黑名单吗？移出后将恢复正常添加与录制。", "移出"))
        {
            return;
        }
        AppServices.Blacklist.Delete(row.Id);
        ShowInfo($"已将主播「{row.Nickname}」移出黑名单", InfoBarSeverity.Success);
        LoadData();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        LoadData();
    }

    private void ShowInfo(string message, InfoBarSeverity severity)
    {
        PageInfo.Severity = severity;
        PageInfo.Message = message;
        PageInfo.IsOpen = true;
    }

    private async Task<bool> ConfirmAsync(string title, string content, string primaryText)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = primaryText,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
