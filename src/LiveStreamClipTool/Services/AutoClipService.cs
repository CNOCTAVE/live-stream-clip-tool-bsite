// Copyright (c) 2026 cnoctave.top
// SPDX-License-Identifier: GPL-3.0-or-later
// This file is part of LiveStreamClipTool; see LICENSE for the full license text.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiveStreamClipTool.Data;
using LiveStreamClipTool.Models;

namespace LiveStreamClipTool.Services;

/// <summary>
/// 录制停止后的自动切片：任务持久化在 SQLite 的 clip_queue 表里，
/// 后台 worker 依次取出，调用移植自原项目 auto_segments 的检测脚本找出内容片段，
/// 再用 ffmpeg 逐段切出 mp4，写入 clips 表。
/// 开始前会检查 CPU 总占用与最高单核占用，过高时等待，避免和录制/观看抢占资源。
/// </summary>
/// <summary>
/// 任务自身的输入不可处理（如 ffmpeg 报错）时抛出：
/// 该任务将从队列中直接清除，而不是标记 error 留在库里。
/// </summary>
public sealed class QueueTaskClearedException : Exception
{
    public QueueTaskClearedException(string message) : base(message)
    {
    }
}

public sealed class AutoClipService
{
    private readonly SettingsStore _settings;
    private readonly PathService _paths;
    private readonly RecordingRepository _recordings;
    private readonly ClipRepository _clips;
    private readonly ClipQueueRepository _queue;
    private readonly DependencyService _deps;
    private readonly WhisperService _whisper;
    private int _running;
    private long _runningClipId = -1;

    public AutoClipService(
        SettingsStore settings,
        PathService paths,
        RecordingRepository recordings,
        ClipRepository clips,
        ClipQueueRepository queue,
        DependencyService deps,
        WhisperService whisper)
    {
        _settings = settings;
        _paths = paths;
        _recordings = recordings;
        _clips = clips;
        _queue = queue;
        _deps = deps;
        _whisper = whisper;
    }

    public event EventHandler? Changed;
    public event Action<string>? Log;
    public event Action<double, string>? ProgressChanged;

    public bool IsBusy => Volatile.Read(ref _running) == 1;

    public long? RunningClipId
    {
        get
        {
            var value = Interlocked.Read(ref _runningClipId);
            return value > 0 ? value : null;
        }
    }

    /// <summary>录播停止时调用：写入数据库队列并唤醒后台 worker。</summary>
    public void Queue(long recordingId)
    {
        _queue.EnqueueSlice(recordingId);
        Wake();
    }

    /// <summary>合并切片任务插到队列首位，与切片/识别任务串行执行。</summary>
    public bool QueueMerge(MergePayload payload)
    {
        if (payload.ClipIds.Count < 2 || payload.OutputPath.Length == 0)
        {
            return false;
        }
        _queue.EnqueueMerge(payload);
        Wake();
        return true;
    }

    public (string Status, string LastError)? GetTranscribeTask(long clipId)
    {
        var task = _queue.FindByClip(clipId);
        return task is null ? null : (task.Value.Status, task.Value.LastError);
    }

    /// <summary>把切片加入识别队列；force 会清掉已结束的旧任务再重新入队。</summary>
    public bool QueueTranscribe(long clipId, bool force = false)
    {
        if (force)
        {
            var task = _queue.FindByClip(clipId);
            if (task is not null)
            {
                if (task.Value.Status == "running")
                {
                    return false;
                }
                _queue.DeleteByClip(clipId);
            }
        }
        var added = _queue.EnqueueTranscribe(clipId);
        if (added)
        {
            Wake();
        }
        return added;
    }

    /// <summary>应用启动时调用：把上次异常退出遗留的 running 任务改回 pending，并接着处理。</summary>
    public void ResumePending()
    {
        _queue.ResetRunning();
        Wake();
    }

    public int PendingCount() => _queue.CountPending();

    /// <summary>清空等待中的任务；正在执行的任务会继续完成，不会被中断。</summary>
    public int ClearQueue()
    {
        var cleared = _queue.ClearPending();
        Changed?.Invoke(this, EventArgs.Empty);
        return cleared;
    }

    private void Wake()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) == 0)
        {
            _ = Task.Run(ProcessQueueAsync);
        }
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            while (true)
            {
                // 先等资源再取任务：等待 CPU 期间用户可能清空队列，
                // 这样不会出现「已清空却仍执行一条」的情况。
                QueueTask? task;
                try
                {
                    if (!_queue.HasPending())
                    {
                        break;
                    }
                    await WaitForCpuAsync();
                    task = _queue.GetNextPending();
                }
                catch (Exception ex)
                {
                    // 取任务阶段被打断不能让 worker 静默死亡，否则队列会无提示挂死
                    Log?.Invoke($"队列任务获取失败：{ex.Message}，8 秒后重试");
                    await Task.Delay(TimeSpan.FromSeconds(8));
                    continue;
                }
                if (task is null)
                {
                    break;
                }
                try
                {
                    _queue.MarkRunning(task.Id);
                    if (task.TaskType == "transcribe" && task.ClipId is long clipId)
                    {
                        await ProcessTranscribeAsync(clipId);
                    }
                    else if (task.TaskType == "slice" && task.RecordingId is long recordingId)
                    {
                        await ProcessOneAsync(recordingId);
                    }
                    else if (task.TaskType == "merge")
                    {
                        await ProcessMergeAsync(task.Payload);
                    }
                    else
                    {
                        throw new InvalidOperationException("队列任务缺少目标");
                    }
                    _queue.MarkDone(task.Id);
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"自动任务失败：{ex.Message}");
                    try
                    {
                        if (ex is QueueTaskClearedException)
                        {
                            // 输入不可处理：直接从队列清除该任务
                            _queue.DeleteById(task.Id);
                            Log?.Invoke($"任务 {task.Id} 已从队列清除");
                        }
                        else
                        {
                            _queue.MarkError(task.Id, ex.Message);
                        }
                    }
                    catch (Exception markEx)
                    {
                        Log?.Invoke($"任务 {task.Id} 状态标记失败：{markEx.Message}");
                    }
                }
                NotifyChanged();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
            NotifyChanged();
            // 收尾瞬间可能又有新任务入队（Queue 看到 running=1 不会启动新 worker）
            if (_queue.HasPending())
            {
                Wake();
            }
        }
    }

    /// <summary>通知界面刷新；订阅者（页面）抛异常不能拖垮队列 worker。</summary>
    private void NotifyChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"队列状态刷新失败：{ex.Message}");
        }
    }

    private async Task WaitForCpuAsync()
    {
        var announced = false;
        var waitCycles = 0;
        while (true)
        {
            var s = _settings.Current;
            if (s.CpuTotalThreshold <= 0 && s.CpuCoreThreshold <= 0)
            {
                return;
            }
            var usage = await CpuSampler.SampleAsync();
            if (usage.TotalPercent < 0)
            {
                return; // 采样失败时不阻塞切片
            }
            var totalOver = s.CpuTotalThreshold > 0 &&
                            usage.TotalPercent >= s.CpuTotalThreshold;
            var coreOver = s.CpuCoreThreshold > 0 &&
                           usage.MaxCorePercent >= s.CpuCoreThreshold;
            if (!totalOver && !coreOver)
            {
                return;
            }
            if (!announced)
            {
                announced = true;
                Log?.Invoke(
                    $"CPU 占用较高（总 {usage.TotalPercent:0}% / 最高单核 {usage.MaxCorePercent:0}%），暂停切片等待资源空闲");
                ProgressChanged?.Invoke(0, "等待 CPU 空闲");
            }
            else if (++waitCycles % 15 == 0)
            {
                // 长时间等待时周期性提醒，避免被误认为队列挂死
                Log?.Invoke(
                    $"仍在等待 CPU 空闲（总 {usage.TotalPercent:0}% / 最高单核 {usage.MaxCorePercent:0}%，阈值 总 {s.CpuTotalThreshold}% / 单核 {s.CpuCoreThreshold}%）");
            }
            await Task.Delay(TimeSpan.FromSeconds(8));
        }
    }

    private async Task ProcessOneAsync(long recordingId)
    {
        var recording = _recordings.GetById(recordingId)
            ?? throw new InvalidOperationException("录播记录不存在");

        if (!File.Exists(recording.FilePath))
        {
            throw new InvalidOperationException($"录播文件不存在（{recording.FilePath}）");
        }

        var ffmpeg = _deps.FindFfmpegPath();
        var python = _deps.FindPythonPath();
        if (ffmpeg.Length == 0 || python.Length == 0)
        {
            throw new InvalidOperationException("缺少 ffmpeg 或 python，请先到「依赖管理」安装");
        }

        var script = Path.Combine(AppContext.BaseDirectory, "Tools", "slice_detect.py");
        if (!File.Exists(script))
        {
            throw new InvalidOperationException($"检测脚本不存在（{script}）");
        }

        _paths.EnsureBaseDirs();
        var nickname = string.IsNullOrWhiteSpace(recording.StreamerNickname)
            ? recording.RoomId
            : recording.StreamerNickname;
        var jsonPath = Path.Combine(_paths.TempDir,
            $"segments_{recording.Id}_{DateTime.Now:yyyyMMddHHmmss}.json");

        var settings = _settings.Current;
        Log?.Invoke($"[{nickname}] 开始自动切片分析：{Path.GetFileName(recording.FilePath)}");
        ProgressChanged?.Invoke(0, "正在分析音频");

        var psi = new ProcessStartInfo
        {
            FileName = python,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in new[]
        {
            script,
            "--input", recording.FilePath,
            "--output", jsonPath,
            "--ffmpeg", ffmpeg,
            "--min-seg", settings.MinSegmentSeconds.ToString(),
            "--max-seg", settings.MaxSegmentSeconds.ToString(),
            "--min-gap", settings.MergeGapSeconds.ToString(),
            "--snap", "90"
        })
        {
            psi.ArgumentList.Add(a);
        }

        var detectOk = false;
        using (var proc = new Process { StartInfo = psi })
        {
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    Log?.Invoke("检测：" + e.Data.Trim());
                }
            };
            proc.Start();
            proc.BeginErrorReadLine();

            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync()) is not null)
            {
                if (line.StartsWith("PROGRESS\t", StringComparison.Ordinal))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 3 &&
                        double.TryParse(parts[1], out var pct))
                    {
                        ProgressChanged?.Invoke(pct * 0.6, parts[2]);
                    }
                }
                else if (line.StartsWith("INFO\t", StringComparison.Ordinal))
                {
                    Log?.Invoke(line[5..]);
                }
            }
            try
            {
                // 检测脚本同样可能对损坏输入空转，看门狗兜底
                await WaitForExitAsync(proc, TimeSpan.FromMinutes(30));
            }
            catch (TimeoutException)
            {
                TryKillTree(proc);
                throw new InvalidOperationException("自动切片分析超时（>30 分钟），已终止");
            }
            detectOk = proc.ExitCode == 0 && File.Exists(jsonPath);
            if (!detectOk)
            {
                throw new InvalidOperationException($"自动切片分析失败（退出码 {proc.ExitCode}）");
            }
        }

        List<(double Start, double End)> segments;
        try
        {
            segments = await ReadSegmentsAsync(jsonPath);
        }
        finally
        {
            try
            {
                File.Delete(jsonPath);
            }
            catch
            {
                // ignore
            }
        }

        if (segments.Count == 0)
        {
            Log?.Invoke($"[{nickname}] 未检测到有效片段，未生成切片");
            ProgressChanged?.Invoke(100, "未检测到有效片段");
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var clipDir = _paths.StreamerClipDir(nickname);
        Directory.CreateDirectory(clipDir);
        var baseName = PathService.SanitizePart(Path.GetFileNameWithoutExtension(recording.FilePath));
        var clipTitleBase = recording.StreamerUid == StreamerRepository.LocalUid
            ? Path.GetFileNameWithoutExtension(recording.FilePath)
            : string.IsNullOrWhiteSpace(recording.RoomTitle)
                ? nickname
                : recording.RoomTitle;
        var made = 0;

        for (var i = 0; i < segments.Count; i++)
        {
            var (start, end) = segments[i];
            var duration = Math.Max(0.5, end - start);
            var fileName = $"{baseName}_第{i + 1:00}段_{FmtClock(start)}~{FmtClock(end)}.mp4";
            var outPath = UniquePath(Path.Combine(clipDir, fileName));
            ProgressChanged?.Invoke(60 + 40.0 * i / segments.Count,
                $"正在切第 {i + 1}/{segments.Count} 段");

            var ok = await CutAsync(ffmpeg, recording.FilePath, outPath, start, duration);
            if (!ok)
            {
                Log?.Invoke($"[{nickname}] 第 {i + 1} 段切片失败，已跳过");
                continue;
            }

            var clip = new Clip
            {
                RecordingId = recording.Id,
                StreamerId = recording.StreamerId,
                Title = $"{clipTitleBase} 第{i + 1}段",
                FilePath = outPath,
                ClipTime = recording.StartedAt.AddSeconds(start),
                DurationSeconds = duration
            };
            clip.Id = _clips.Insert(clip);
            made++;
            _queue.EnqueueTranscribe(clip.Id);
            Log?.Invoke($"[{nickname}] 已生成切片：{Path.GetFileName(outPath)}（{RecordingService.FormatDuration(duration)}），已加入语音识别队列");
            Changed?.Invoke(this, EventArgs.Empty);
        }

        ProgressChanged?.Invoke(100, $"完成，共 {made} 段");
        Log?.Invoke($"[{nickname}] 自动切片完成，共生成 {made} 段");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>按切片时间顺序合并选中的切片，保留原切片，结果作为新切片写入数据库。</summary>
    private async Task ProcessMergeAsync(string payloadJson)
    {
        var payload = MergePayload.Deserialize(payloadJson)
            ?? throw new InvalidOperationException("合并任务参数无效");
        if (payload.ClipIds.Count < 2)
        {
            throw new InvalidOperationException("合并任务缺少切片");
        }

        var clips = payload.ClipIds
            .Select(id => _clips.GetById(id))
            .Where(clip => clip is not null)
            .Select(clip => clip!)
            .OrderBy(clip => clip.ClipTime)
            .ThenBy(clip => clip.Id)
            .ToList();
        if (clips.Count != payload.ClipIds.Count)
        {
            throw new InvalidOperationException("部分待合并切片记录已被删除");
        }
        foreach (var clip in clips)
        {
            if (!File.Exists(clip.FilePath))
            {
                throw new InvalidOperationException(
                    $"切片文件不存在（{Path.GetFileName(clip.FilePath)}）");
            }
        }

        var ffmpeg = _deps.FindFfmpegPath();
        if (ffmpeg.Length == 0)
        {
            throw new InvalidOperationException("缺少 ffmpeg，请先到「依赖管理」安装");
        }

        var nickname = string.IsNullOrWhiteSpace(payload.StreamerNickname)
            ? "未命名"
            : payload.StreamerNickname;

        // 序号不能沿用入队时的值：连续多次合并的任务在排队期间，
        // 前一次合并尚未入库，入队时算出的最大序号+1会重复。执行时按当前库里的最大序号重算。
        var dir = Path.GetDirectoryName(payload.OutputPath) ?? "";
        if (dir.Length > 0)
        {
            Directory.CreateDirectory(dir);
        }
        var ext = Path.GetExtension(payload.OutputPath);
        var oldBase = Path.GetFileNameWithoutExtension(payload.OutputPath);
        var part = Regex.Replace(oldBase, @"_第\d+段_合并(_\d+)?$", "");
        if (part.Length == 0 || part == oldBase)
        {
            part = PathService.SanitizePart(nickname);
        }
        var sequence = _clips.GetMaxSequence(payload.StreamerId) + 1;
        var fileName = $"{part}_第{sequence:00}段_合并{ext}";
        var outputPath = Path.Combine(dir, fileName);
        for (var i = 2; File.Exists(outputPath); i++)
        {
            fileName = $"{part}_第{sequence:00}段_合并_{i}{ext}";
            outputPath = Path.Combine(dir, fileName);
        }

        Log?.Invoke($"[{nickname}] 开始合并 {clips.Count} 个切片，新序号 第{sequence}段");
        ProgressChanged?.Invoke(0, "正在合并切片");

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");

        // 用 concat 列表文件 + -c copy 直接拼接，避免重新编码。
        var listPath = Path.Combine(_paths.TempDir, $"merge_{Guid.NewGuid():N}.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(listPath)!);
        var lines = clips.Select(clip =>
        {
            var path = Path.GetFullPath(clip.FilePath)
                .Replace('\\', '/').Replace("'", @"'\''");
            return $"file '{path}'";
        });
        await File.WriteAllLinesAsync(listPath, lines);

        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("concat");
        psi.ArgumentList.Add("-safe");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(listPath);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:v:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0?");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add(outputPath);

        try
        {
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var errTask = proc.StandardError.ReadToEndAsync();
            _ = proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();
            var err = await errTask;
            if (proc.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(err)
                    ? ""
                    : err.Trim().Split('\n')[^1].Trim();
                throw new InvalidOperationException(
                    $"合并失败（退出码 {proc.ExitCode}）：{detail}");
            }
        }
        finally
        {
            try
            {
                File.Delete(listPath);
            }
            catch
            {
                // 临时列表删除失败不影响合并结果
            }
        }

        if (!File.Exists(outputPath) || new FileInfo(outputPath).Length <= 1024)
        {
            throw new InvalidOperationException("合并结果文件不存在或为空");
        }

        // 按同样的切片时间顺序合并对应的语音转文字 txt，文件名与合并视频相同（仅扩展名为 .txt）。
        try
        {
            var parts = new List<string>();
            foreach (var clip in clips)
            {
                var txtPath = WhisperService.TranscriptPathFor(clip.FilePath);
                if (!File.Exists(txtPath))
                {
                    continue;
                }
                parts.Add((await File.ReadAllTextAsync(txtPath)).TrimEnd('\r', '\n'));
            }
            if (parts.Count > 0)
            {
                var mergedTxtPath = WhisperService.TranscriptPathFor(outputPath);
                await File.WriteAllTextAsync(mergedTxtPath, string.Join(Environment.NewLine, parts));
                Log?.Invoke($"[{nickname}] 已合并 {parts.Count} 个文字文件：{Path.GetFileName(mergedTxtPath)}");
            }
        }
        catch (Exception ex)
        {
            // 文字文件合并不影响视频合并结果，仅记录日志。
            Log?.Invoke($"[{nickname}] 文字文件合并失败：{ex.Message}");
        }

        var merged = new Clip
        {
            StreamerId = payload.StreamerId,
            RecordingId = null,
            Title = $"{nickname} 第{sequence}段（合并）",
            FilePath = outputPath,
            // 列表按切片时间倒序；锚点是该主播时间最大的切片，往后加一秒，
            // 使合并结果排在它之后一位（即列表最顶部）。旧任务无锚点时退化处理。
            ClipTime = (payload.AnchorClipTime == default
                    ? clips[0].ClipTime
                    : payload.AnchorClipTime).AddSeconds(1),
            DurationSeconds = clips.Sum(clip => clip.DurationSeconds)
        };
        merged.Id = _clips.Insert(merged);

        ProgressChanged?.Invoke(100, $"合并完成，共 {clips.Count} 段");
        Log?.Invoke($"[{nickname}] 已合并 {clips.Count} 个切片：{Path.GetFileName(outputPath)}，新序号 第{sequence}段");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task<List<(double Start, double End)>> ReadSegmentsAsync(string path)
    {
        var text = await File.ReadAllTextAsync(path);
        using var doc = JsonDocument.Parse(text);
        var list = new List<(double, double)>();
        if (!doc.RootElement.TryGetProperty("segments", out var segs) ||
            segs.ValueKind != JsonValueKind.Array)
        {
            return list;
        }
        foreach (var seg in segs.EnumerateArray())
        {
            if (seg.TryGetProperty("start", out var s) &&
                seg.TryGetProperty("end", out var e) &&
                s.ValueKind == JsonValueKind.Number &&
                e.ValueKind == JsonValueKind.Number)
            {
                var start = s.GetDouble();
                var end = e.GetDouble();
                if (end > start + 1)
                {
                    list.Add((start, end));
                }
            }
        }
        return list;
    }

    private async Task<bool> CutAsync(
        string ffmpeg, string input, string output, double start, double duration)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in new[]
        {
            "-hide_banner", "-loglevel", "error",
            "-ss", start.ToString("0.###"),
            "-i", input,
            "-t", duration.ToString("0.###"),
            "-map", "0:v:0?",
            "-map", "0:a:0?",
            "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "21",
            "-c:a", "aac", "-b:a", "192k", "-ar", "48000",
            "-sn", "-dn",
            "-movflags", "+faststart",
            "-y", output
        })
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var errTask = proc.StandardError.ReadToEndAsync();
        _ = proc.StandardOutput.ReadToEndAsync();
        await WatchCutProcessAsync(proc, output, duration, errTask);
        var err = await errTask;
        if (proc.ExitCode != 0)
        {
            // ffmpeg 报错说明该输入无法处理，直接清除队列任务，避免空转或无限重试
            throw new QueueTaskClearedException(TrimFfmpegError(err));
        }
        return File.Exists(output) && new FileInfo(output).Length > 1024;
    }

    private async Task ProcessTranscribeAsync(long clipId)
    {
        var clip = _clips.GetById(clipId)
            ?? throw new InvalidOperationException("切片记录不存在");
        var sourcePath = clip.FilePath;
        if (!File.Exists(sourcePath))
        {
            throw new InvalidOperationException($"切片文件不存在（{sourcePath}）");
        }

        Interlocked.Exchange(ref _runningClipId, clipId);
        try
        {
            var fileName = Path.GetFileName(sourcePath);
            Log?.Invoke($"开始语音转文字：{fileName}");
            ProgressChanged?.Invoke(0, "正在识别语音");

            var stage = new Progress<string>(message => ProgressChanged?.Invoke(-1, message));
            var progress = new Progress<double>(percent => ProgressChanged?.Invoke(percent, "正在识别语音"));
            var text = await _whisper.TranscribeAsync(sourcePath, stage, progress);

            var transcriptPath = WhisperService.TranscriptPathFor(sourcePath);
            var latest = _clips.GetById(clipId);
            if (latest is null)
            {
                TryDeleteFile(transcriptPath);
                Log?.Invoke($"切片已删除，已清理文字文件：{Path.GetFileName(transcriptPath)}");
                return;
            }
            if (!string.Equals(latest.FilePath, sourcePath, StringComparison.OrdinalIgnoreCase))
            {
                var movedPath = WhisperService.TranscriptPathFor(latest.FilePath);
                try
                {
                    File.Move(transcriptPath, movedPath, overwrite: true);
                    transcriptPath = movedPath;
                    Log?.Invoke("识别期间切片已改名，文字文件已跟随改名");
                }
                catch (Exception ex)
                {
                    Log?.Invoke("文字文件跟随切片改名失败：" + ex.Message);
                }
            }

            if (text.Length == 0)
            {
                ProgressChanged?.Invoke(100, "未识别到语音");
                Log?.Invoke($"未识别到语音：{Path.GetFileName(transcriptPath)}");
            }
            else
            {
                ProgressChanged?.Invoke(100, "语音转文字完成");
                Log?.Invoke($"语音转文字完成：{Path.GetFileName(transcriptPath)}（{text.Length} 字）");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _runningClipId, -1);
        }
    }

    /// <summary>
    /// 等待子进程退出，超时抛 TimeoutException。
    /// ffmpeg/python 子进程对损坏的输入可能空转（CPU 100% 且无输出、永不退出），
    /// 无限等待会堵死整个队列，必须设看门狗。
    /// </summary>
    private static async Task WaitForExitAsync(Process proc, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException();
        }
    }

    /// <summary>
    /// ffmpeg 切片看门狗：
    /// 启动 10 秒起每 10 秒用纯文本方式检查输出文件——若大小始终不足 1KB 且不再增长，
    /// 判定 ffmpeg 内部报错空转，立即整树终止并从队列清除该任务；
    /// 否则最多等满 30 分钟硬上限。
    /// </summary>
    private async Task WatchCutProcessAsync(
        Process proc, string output, double duration, Task<string> errTask)
    {
        var deadline = DateTime.UtcNow + TimeoutForCut(duration);
        long lastSize = -1;
        while (true)
        {
            if (proc.WaitForExit(0))
            {
                return;
            }
            if (DateTime.UtcNow >= deadline)
            {
                TryKillTree(proc);
                await TryReadStderr(errTask);
                Log?.Invoke($"ffmpeg 切片超时（>{TimeoutForCut(duration).TotalMinutes:0} 分钟），已终止：" +
                            Path.GetFileName(output));
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(10));
            var size = File.Exists(output) ? new FileInfo(output).Length : 0;
            if (size < 1024 && size == lastSize)
            {
                TryKillTree(proc);
                var stderrTail = await TryReadStderr(errTask);
                Log?.Invoke("ffmpeg 输出无增长，疑似内部报错，已终止：" +
                            Path.GetFileName(output));
                throw new QueueTaskClearedException(TrimFfmpegError(stderrTail));
            }
            lastSize = size;
        }
    }

    /// <summary>单段切片的看门狗上限。</summary>
    private static TimeSpan TimeoutForCut(double durationSeconds) => TimeSpan.FromMinutes(30);

    /// <summary>尽量读取已启动的 stderr 收集任务，最多等 5 秒。</summary>
    private static async Task<string> TryReadStderr(Task<string> errTask)
    {
        var done = await Task.WhenAny(errTask, Task.Delay(TimeSpan.FromSeconds(5)));
        return done == errTask ? await errTask : "";
    }

    /// <summary>取 ffmpeg stderr 的最后一行作为错误摘要。</summary>
    private static string TrimFfmpegError(string stderr)
    {
        var tail = stderr.Trim();
        if (tail.Length == 0)
        {
            return "ffmpeg 退出码非 0（无 stderr 输出）";
        }
        return "ffmpeg：" + tail.Split('\n')[^1].Trim();
    }

    /// <summary>连同子进程一起终止（chocolatey 的 ffmpeg 垫片会另起真实 ffmpeg 子进程）。</summary>
    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程可能已自行退出
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 文件可能被占用或已删除
        }
    }

    private static string FmtClock(double seconds)
    {
        var t = (int)Math.Round(Math.Max(0, seconds));
        return $"{t / 3600:00}-{t % 3600 / 60:00}-{t % 60:00}";
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name}_{i}{ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
        return path;
    }
}
