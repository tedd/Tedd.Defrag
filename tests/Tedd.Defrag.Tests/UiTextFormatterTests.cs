using Tedd.Defrag.Core;
using Tedd.Defrag.Desktop;
using Xunit;

namespace Tedd.Defrag.Tests;

public sealed class UiTextFormatterTests
{
    [Fact]
    public void MapRangeOmitsClusterIndexesAndClusterCounts()
    {
        Assert.Equal("Full volume", UiTextFormatter.FormatMapRange(0, 0, 0, 4096, false));
        Assert.Equal("Full volume", UiTextFormatter.FormatMapRange(0, 256_706_815, 256_706_815, 4096, false));

        string zoomed = UiTextFormatter.FormatMapRange(64_000_000, 64_000_000, 256_000_000, 4096, false);
        Assert.Contains("25%", zoomed);
        Assert.Contains("50%", zoomed);
        Assert.Contains("4×", zoomed);
        Assert.DoesNotContain("LCN", zoomed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cluster", zoomed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("64,000,000", zoomed);

        string sampled = UiTextFormatter.FormatMapRange(10_000, 1_000, 1_000_000, 4096, true);
        Assert.Contains("preview", sampled);
        Assert.DoesNotContain("LCN", sampled, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HoverHeaderAndAreaTitleNeverExposeClusterIndexes()
    {
        string header = UiTextFormatter.FormatHoverHeader(228_102_023, 31_337, 256_706_815, 4096);
        Assert.Contains("into volume", header);
        Assert.DoesNotContain("LCN", header, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cluster", header, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("228,102,023", header);

        string startHeader = UiTextFormatter.FormatHoverHeader(0, 31_337, 256_706_815, 4096);
        Assert.StartsWith("Start of volume", startHeader);

        string areaTitle = UiTextFormatter.FormatAreaTitle(228_102_023, 31_337, 256_706_815, 4096);
        Assert.StartsWith("Files at ", areaTitle);
        Assert.DoesNotContain("LCN", areaTitle, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cluster", areaTitle, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("228,102,023", areaTitle);
    }

    [Fact]
    public void HoverSummaryOmitsZeroPercentNoiseAndHandlesUnknownOrFreeCells()
    {
        Assert.Equal("Scanning this area…", UiTextFormatter.FormatHoverSummary(new MapCell(100, 0, 0, 0, 0, 0, 0, Unknown: 50)));
        Assert.Equal("Free space", UiTextFormatter.FormatHoverSummary(new MapCell(100, 0, 0, 0, 0, 0, 0)));

        string healthy = UiTextFormatter.FormatHoverSummary(new MapCell(100, 80, 0, 0, 0, 0, 0));
        Assert.Contains("80%", healthy);
        Assert.Contains("used", healthy);
        Assert.DoesNotContain("fragmented", healthy);
        Assert.DoesNotContain("metadata", healthy);
        Assert.DoesNotContain("immovable", healthy);

        string tinyFrag = UiTextFormatter.FormatHoverSummary(new MapCell(10_000, 9_500, 1, 0, 0, 0, 0));
        Assert.Contains("<1% fragmented", tinyFrag);
        Assert.DoesNotContain("0% fragmented", tinyFrag);
    }

    [Fact]
    public void HighlightedFileShowsSizeAndFragmentsWithoutClusterCount()
    {
        var fragmented = new MapFileSelection(1, @"C:\data\video.mkv", "", 16 * 1024 * 1024, 4096, 12, "Eligible", []);
        string text = UiTextFormatter.FormatHighlightedFile(fragmented);
        Assert.Contains(@"C:\data\video.mkv", text);
        Assert.Contains("16 MiB", text);
        Assert.Contains("12 fragments", text);
        Assert.DoesNotContain("cluster", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("4,096", text);

        var contiguous = new MapFileSelection(2, @"C:\data\clean.bin", "", 4096, 1, 1, "Contiguous", []);
        Assert.Contains("Contiguous", UiTextFormatter.FormatHighlightedFile(contiguous));
    }

    [Fact]
    public void ActivityDescriptionExplainsLiveStateInPlainLanguage()
    {
        var now = DateTimeOffset.UtcNow;

        var scanning = new JobSnapshot(Guid.NewGuid(), @"C:\", Operation.Analyze, JobState.Scanning,
            "Reading file table", 0.42, 0, 50_000, 0, 0, now, TotalProgress: 0.42,
            Diagnostics: new JobDiagnostics(new WorkProgress("Scanning", 50_000, 100_000, "records", BytesProcessed: 200 * 1024 * 1024, ElapsedMilliseconds: 1000),
                null, null, 8, 10, 1024, 100, "SIMD"));
        var (scanHeadline, scanDetail) = UiTextFormatter.DescribeActivity(scanning);
        Assert.Equal("Analyzing drive", scanHeadline);
        Assert.Contains("Reading file table", scanDetail);
        Assert.Contains("200 MiB/s", scanDetail);

        var running = new JobSnapshot(Guid.NewGuid(), @"C:\", Operation.MinimumWrite, JobState.Running,
            @"C:\Data\large.bin", 0.5, 64 * 1024 * 1024, 100, 10, 100, now, TotalProgress: 0.5);
        var (runHeadline, runDetail) = UiTextFormatter.DescribeActivity(running);
        Assert.Equal("Minimum-write defrag in progress", runHeadline);
        Assert.Contains(@"Moving C:\Data\large.bin", runDetail);
        Assert.Contains("64 MiB moved", runDetail);

        var done = running with { State = JobState.Completed, Progress = 1, TotalProgress = 1, Message = "Eligible optimization complete." };
        var (doneHeadline, _) = UiTextFormatter.DescribeActivity(done);
        Assert.Equal("Minimum-write defrag complete", doneHeadline);
    }

    [Fact]
    public void VolumeSubtitleOmitsBytesPerCluster()
    {
        var vol = new VolumeInfo("id", @"C:\", "System", "NTFS", 1024L * 1024 * 1024 * 500, 1024L * 1024 * 1024 * 100,
            4096, SeekPenalty: false, TrimEnabled: true, [], "High");
        string subtitle = UiTextFormatter.FormatVolumeSubtitle(vol, null, false, 0, false);
        Assert.Contains("NTFS", subtitle);
        Assert.Contains("SSD", subtitle);
        Assert.DoesNotContain("4,096", subtitle);
        Assert.DoesNotContain("cluster", subtitle, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HistoryEntryUsesFriendlyOperationAndStateNames()
    {
        string entry = UiTextFormatter.FormatHistoryEntry(DateTimeOffset.UtcNow, @"C:\", Operation.MinimumWrite, JobState.Completed);
        Assert.Contains("Minimum-write defrag", entry);
        Assert.Contains("Complete", entry);
        Assert.DoesNotContain("MinimumWrite", entry);
    }
}
