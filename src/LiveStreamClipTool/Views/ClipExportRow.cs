// Copyright (c) 2026 cnoctave.top
// SPDX-License-Identifier: GPL-3.0-or-later
// This file is part of LiveStreamClipTool; see LICENSE for the full license text.

using LiveStreamClipTool.Common;

namespace LiveStreamClipTool.Views;

public sealed class ClipExportRow : ObservableObject
{
    private bool _isSelected;

    public long Id { get; set; }
    public long StreamerId { get; set; }
    public string StreamerNickname { get; set; } = "";
    public DateTime ClipTime { get; set; }
    public string Title { get; set; } = "";
    public string MetaText { get; set; } = "";
    public string FileName { get; set; } = "";
    public string FilePath { get; set; } = "";
    public double DurationSeconds { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}
