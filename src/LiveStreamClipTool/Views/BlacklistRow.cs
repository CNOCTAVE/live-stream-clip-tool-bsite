// Copyright (c) 2026 cnoctave.top
// SPDX-License-Identifier: GPL-3.0-or-later
// This file is part of LiveStreamClipTool; see LICENSE for the full license text.

namespace LiveStreamClipTool.Views;

public sealed class BlacklistRow
{
    public long Id { get; set; }
    public string Uid { get; set; } = "";
    public string Nickname { get; set; } = "";
    public string RoomId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string CreatedText { get; set; } = "";
}
