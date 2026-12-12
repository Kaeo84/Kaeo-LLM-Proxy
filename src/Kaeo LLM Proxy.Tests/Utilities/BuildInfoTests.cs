using System.Text.RegularExpressions;
using Kaeo.LlmProxy.Core.Models;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Utilities;

/// <summary>
/// The dashboard Help card is the user's answer to "am I actually running the build I think I am?",
/// so the identity it reports has to be well formed and self-consistent. These tests run against the
/// real Core assembly, which is stamped by <c>Directory.Build.props</c>, so they also fail if the
/// versioning props stop being applied.
/// </summary>
public sealed class BuildInfoTests
{
    private static readonly Regex _fourPart = new(@"^\d+\.\d+\.\d+\.\d+$", RegexOptions.Compiled);

    private static readonly Regex _isoUtc = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", RegexOptions.Compiled);

    [Fact]
    public void VersionText_IsAFourPartNumberWithoutMetadataSuffix()
    {
        Assert.NotNull(BuildInfo.Version);
        Assert.Matches(_fourPart, BuildInfo.VersionText);
        Assert.DoesNotContain('+', BuildInfo.VersionText);
    }

    [Fact]
    public void BuildNumber_IsTheIncrementingFieldOfTheVersion()
    {
        // The fourth version field is the one that moves on every compile, which is the whole point of
        // the feature; it must agree with the version rather than being derived a second time.
        Assert.Equal(BuildInfo.Version?.Revision, BuildInfo.BuildNumber);

        // Directory.Build.props derives the build field from a CI counter or from days since
        // 2024-01-01, so it can never be zero. A zero here means the props stopped being applied and
        // every assembly is silently back to reporting 1.0.0.0.
        // Directory.Build.props derives the incrementing field from a CI counter or from days since
        // 2024-01-01, so it can never be zero. A zero here means the versioning props stopped being
        // applied and every assembly is silently back to reporting 1.0.0.0.
        Assert.True(
            BuildInfo.BuildNumber > 0,
            $"Build number {BuildInfo.BuildNumber?.ToString() ?? "is null"} for version {BuildInfo.VersionText}.");
    }

    [Fact]
    public void InformationalVersion_CarriesTheDisplayedVersion()
    {
        // VersionText is InformationalVersion with any source-revision suffix trimmed, so the two
        // must agree up to the '+'.
        int plus = BuildInfo.InformationalVersion.IndexOf('+', StringComparison.Ordinal);
        string trimmed = plus > 0 ? BuildInfo.InformationalVersion[..plus] : BuildInfo.InformationalVersion;

        Assert.Equal(BuildInfo.VersionText, trimmed);
    }

    [Fact]
    public void BuiltUtc_IsUtcAndRenderedSortable()
    {
        Assert.NotNull(BuildInfo.BuiltUtc);
        Assert.Equal(DateTimeKind.Utc, BuildInfo.BuiltUtc!.Value.Kind);
        Assert.Matches(_isoUtc, BuildInfo.BuiltUtcText);

        // The rendered text must round-trip to the same instant, or the dashboard's "built N ago"
        // would be computed from a different moment than the one shown.
        bool parsed = DateTime.TryParseExact(
            BuildInfo.BuiltUtcText,
            "yyyy-MM-ddTHH:mm:ss'Z'",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out DateTime roundTrip);

        Assert.True(parsed);

        // The rendering is second-precision by design, so the instant it decodes to is BuildInfo.BuiltUtc
        // with the sub-second part dropped — not a different moment.
        DateTime toTheSecond = BuildInfo.BuiltUtc!.Value.AddTicks(-(BuildInfo.BuiltUtc.Value.Ticks % TimeSpan.TicksPerSecond));
        Assert.Equal(toTheSecond, roundTrip);
    }

    [Fact]
    public void BuiltUtc_IsPlausibleForThisBuild()
    {
        // Versioning starts at 2024-01-01, and a build time in the future would make every
        // "N ago" label read as a negative duration.
        DateTime built = BuildInfo.BuiltUtc!.Value;
        Assert.InRange(built, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.UtcNow.AddDays(1));
    }

    [Fact]
    public void Load_ThrowsForNullAssembly()
    {
        Assert.Throws<ArgumentNullException>(() => BuildInfo.Load(null!));
    }

    [Fact]
    public void Load_ReadsTheTestAssemblyAsAFourPartVersion()
    {
        // Same props, different assembly: every project in the solution must be stamped, not just Core.
        BuildInfo.BuildInfoValues values = BuildInfo.Load(typeof(BuildInfoTests).Assembly);

        Assert.Matches(_fourPart, values.VersionText);
        Assert.NotNull(values.Version);
        Assert.Equal(values.Version!.Revision, values.BuildNumber);
    }
}