using Microsoft.Extensions.Configuration;
using VisualAgentWorkflow.Studio;
using Xunit;

namespace VisualAgentWorkflow.Studio.Tests;

/// <summary>The iterator-authoring preview gate is host configuration only, off unless an operator turns it on.</summary>
public sealed class StudioEditorOptionsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void Iterator_authoring_is_off_when_nothing_is_configured()
    {
        Assert.False(StudioEditorOptions.FromConfiguration(Config()).AllowIteratorAuthoring);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("false", false)]
    public void The_workflow_studio_key_turns_iterator_authoring_on_or_off(string value, bool expected)
    {
        Assert.Equal(expected, StudioEditorOptions.FromConfiguration(Config(("WorkflowStudio:AllowIteratorAuthoring", value))).AllowIteratorAuthoring);
    }

    [Fact]
    public void The_double_underscore_environment_variable_form_binds_to_the_same_key()
    {
        const string variable = "VAWTEST_WorkflowStudio__AllowIteratorAuthoring";
        Environment.SetEnvironmentVariable(variable, "true");
        try
        {
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables("VAWTEST_").Build();
            Assert.True(StudioEditorOptions.FromConfiguration(configuration).AllowIteratorAuthoring);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public void An_unparseable_value_fails_instead_of_silently_enabling_the_preview()
    {
        Assert.Throws<InvalidOperationException>(() =>
            StudioEditorOptions.FromConfiguration(Config(("WorkflowStudio:AllowIteratorAuthoring", "maybe"))));
    }
}
