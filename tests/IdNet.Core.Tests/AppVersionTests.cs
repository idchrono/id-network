using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>AppVersion.Compare: ordinal ordering of the YYYY.MM.DD.HHMMSS build stamps — chronological order for distinct
/// stamps (same-day times and cross-year), equality, "dev" sorting older than any real stamp in both directions, and null/empty
/// inputs sorting oldest like dev.</summary>
public class AppVersionTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Distinct_Stamps_Order_Chronologically()
    {
        // Same day, different times.
        Assert.True(AppVersion.Compare("2026.10.09.031307", "2026.10.09.154500") < 0);
        Assert.True(AppVersion.Compare("2026.10.09.154500", "2026.10.09.031307") > 0);

        // Cross-year: the last second of one year is older than the first of the next.
        Assert.True(AppVersion.Compare("2025.12.31.235959", "2026.01.01.000000") < 0);
        Assert.True(AppVersion.Compare("2027.01.01.000000", "2026.12.31.235959") > 0);

        // A chain of stamps from one release train stays ordered pairwise.
        var stamps = new[] { "2026.10.08.153000", "2026.10.09.031307", "2026.10.09.154500" };
        for (int i = 0; i < stamps.Length - 1; i++)
        {
            Assert.True(AppVersion.Compare(stamps[i], stamps[i + 1]) < 0);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Equal_Stamps_Return_Zero()
    {
        Assert.Equal(0, AppVersion.Compare("2026.10.09.031307", "2026.10.09.031307"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dev_Sorts_Older_Than_Any_Real_Stamp_In_Both_Directions()
    {
        Assert.True(AppVersion.Compare("dev", "2025.01.01.000000") < 0); // even the oldest plausible stamp beats dev
        Assert.True(AppVersion.Compare("2026.10.09.031307", "dev") > 0);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Null_And_Empty_Sort_Oldest_Like_Dev()
    {
        // All three mean "no version known" and compare equal to each other...
        Assert.Equal(0, AppVersion.Compare(null, null));
        Assert.Equal(0, AppVersion.Compare("", ""));
        Assert.Equal(0, AppVersion.Compare("dev", ""));

        // ...and all sort older than any real stamp in both directions.
        Assert.True(AppVersion.Compare(null, "2026.10.09.031307") < 0);
        Assert.True(AppVersion.Compare("", "2025.01.01.000000") < 0);
        Assert.True(AppVersion.Compare("2026.10.09.031307", null) > 0);
    }

}
