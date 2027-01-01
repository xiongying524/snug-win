using System;
using System.IO;
using System.Linq;
using SnugWin.Core.PhoneScreen;
using SnugWin.Windows.Display;
using SnugWin.Windows.Sensing;
using Xunit;

namespace SnugWin.Core.Tests;

public sealed class ParsecDisplayBackendTests
{
    [Fact]
    public void PickRegisteredWidths_CapsAtFourDistinctSlotsAndIncludesBaseAndMax()
    {
        var fit = ScreenFit.Standard; // 540x950 ladder with many steps
        var picked = ParsecPhoneDisplayService.PickRegisteredWidths(fit);

        Assert.InRange(picked.Count, 1, 4);
        Assert.Contains(fit.BaseWidth, picked);
        Assert.Equal(fit.Widths[^1], picked[^1]);
        Assert.Equal(picked.Count, picked.Select(fit.PixelSize).Distinct().Count());
    }

    [Fact]
    public void ResolveRegisteredWidth_PicksNarrowestCoveringStepOrClampsToMax()
    {
        int[] registered = [540, 720, 900, 1080];

        Assert.Equal(540, ParsecPhoneDisplayService.ResolveRegisteredWidth(registered, 540, 500));
        Assert.Equal(540, ParsecPhoneDisplayService.ResolveRegisteredWidth(registered, 540, 540));
        Assert.Equal(720, ParsecPhoneDisplayService.ResolveRegisteredWidth(registered, 540, 620));
        Assert.Equal(1080, ParsecPhoneDisplayService.ResolveRegisteredWidth(registered, 540, 1080));
        Assert.Equal(1080, ParsecPhoneDisplayService.ResolveRegisteredWidth(registered, 540, 1400));
        Assert.Equal(540, ParsecPhoneDisplayService.ResolveRegisteredWidth([], 540, 700));
    }

    [Fact]
    public void UUSensor_ReadLiveLength_ReadsSizeWhileAnotherWriterKeepsFileOpen()
    {
        string path = Path.Combine(Path.GetTempPath(), $"snug-live-{Guid.NewGuid():N}.slog");
        try
        {
            using var writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            writer.Write(new byte[128]);
            writer.Flush(flushToDisk: true);
            Assert.Equal(128, UUSensor.ReadLiveLength(new FileInfo(path)));

            writer.Write(new byte[64]);
            writer.Flush(flushToDisk: true);
            Assert.Equal(192, UUSensor.ReadLiveLength(new FileInfo(path)));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
