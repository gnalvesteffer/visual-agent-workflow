using Microsoft.Extensions.Configuration;
using Xunit;

namespace VisualAgentWorkflow.Studio.Tests;

/// <summary>Decision 0070, increment 2c: the Studio host setting for the Sequence abandon grace is unset by default and validated.</summary>
public sealed class StudioSequenceDrainSettingTests
{
    private static IConfiguration Config(params (string, string)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Item1, v => (string?)v.Item2)).Build();

    [Fact]
    public void The_grace_is_unset_by_default_and_unrelated_keys_never_set_it() =>
        Assert.Null(StudioSequenceDrainSetting.FromConfiguration(Config(("WorkflowStudio:RunStore", "sqlite"))).AbandonGrace);

    [Theory]
    [InlineData("30", 30)]
    [InlineData("0.5", 0.5)]
    public void A_positive_number_of_seconds_sets_the_grace(string value, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), StudioSequenceDrainSetting.FromConfiguration(Config((StudioSequenceDrainSetting.Key, value))).AbandonGrace);

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("86401")]
    [InlineData("Infinity")]
    public void A_zero_negative_or_oversized_value_stops_startup_instead_of_silently_choosing(string value) =>
        Assert.ThrowsAny<Exception>(() => StudioSequenceDrainSetting.FromConfiguration(Config((StudioSequenceDrainSetting.Key, value))));
}
