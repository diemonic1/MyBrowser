using static MyBrowser.DownloadWatch;

namespace MyBrowser.UnitTests;

public class DownloadWatchTests
{
    private static readonly TimeSpan Long = LongSilence, Short = Silence;

    [Fact]
    public void Whole_file_with_the_mark_is_done()
    {
        var file = TestData.NewFile("a.exe", "12345");
        File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        Assert.Equal((Verdict.Done, 5L), Look(file, 5, Short));
        Assert.Equal((Verdict.Done, 5L), Look(file, 0, Short)); // the server did not say the size
    }

    [Fact]
    public void Whole_media_file_without_the_mark_is_stuck_only_after_a_long_silence()
    {
        var file = TestData.NewFile("a.mp4", "12345");
        Assert.Equal((Verdict.Wait, 5L), Look(file, 5, Short));
        Assert.Equal((Verdict.Stuck, 5L), Look(file, 5, Long));
    }

    [Fact]
    public void Security_check_of_a_program_is_never_skipped() =>
        Assert.Equal(Verdict.Wait, Look(TestData.NewFile("a.exe", "12345"), 5, TimeSpan.FromHours(1)).Verdict);

    [Theory]
    [InlineData(9)] // not whole yet: the size goes to the progress bar
    [InlineData(0)] // the server did not say the size
    public void Unfinished_file_only_reports_its_size(long total) => Assert.Equal((Verdict.Wait, 5L), Look(TestData.NewFile("a.mp4", "12345"), total, Long));

    [Fact]
    public void Missing_file_is_waited_for() => Assert.Equal((Verdict.Wait, 0L), Look(TestData.NewFile("a.mp4", "1") + ".none", 1, Long));
}
