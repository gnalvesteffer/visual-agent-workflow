using System.Text.RegularExpressions;
using Xunit;

namespace VisualAgentWorkflow.Studio.Tests;

/// <summary>
/// Contract tests over the shipped responsive CSS. The measured browser audit found the 375 px canvas collapsing to 2 px with the node
/// library open (a hidden-by-container-query splitter still took a grid row because Studio disables that container) and 8 px splitters.
/// These pin the rules that fix both; the geometry itself is only provable in a rendered browser.
/// </summary>
public sealed partial class StudioResponsiveLayoutCssTests
{
    private const string StackedWorkbench = "@media (max-height: 30rem), (max-width: 42rem)";

    [Fact]
    public void Narrow_or_short_viewports_scroll_the_workbench_and_keep_a_canvas_minimum()
    {
        var block = string.Concat(MediaBlocks(Polish, StackedWorkbench));

        Assert.Matches(CanvasMinimum(), block);
        Assert.Contains(".vaw-designer-fields", block, StringComparison.Ordinal);
        Assert.Matches(ScrollContainer(), block);
    }

    [Fact]
    public void Phone_width_hides_the_side_splitters_so_they_cannot_claim_a_grid_row()
    {
        var block = string.Concat(MediaBlocks(Polish, "@media (max-width: 42rem)"));

        Assert.Matches(HiddenHorizontalSplitter(), block);
        Assert.Contains("grid-template-columns: minmax(0, 1fr)", block, StringComparison.Ordinal);
    }

    [Fact]
    public void The_function_editor_container_rules_give_the_five_child_workspace_a_track_per_visible_child()
    {
        var css = File.ReadAllText(Path.Combine(StudioRoot, "wwwroot", "studio.css"));
        var medium = string.Concat(MediaBlocks(css, "@container vaw-function-editor (max-width: 70rem)"));
        var narrow = string.Concat(MediaBlocks(css, "@container vaw-function-editor (max-width: 40rem)"));

        // Library, splitter and canvas: a two-track template once pushed the canvas into a 12rem column and the inspector onto its own row.
        Assert.Contains("grid-template-columns: var(--vaw-library-width, 12rem) .5rem minmax(0, 1fr)", medium, StringComparison.Ordinal);
        Assert.Contains("[data-pane-resizer=\"inspector\"] { display: none; }", medium, StringComparison.Ordinal);
        Assert.Contains(".vaw-pane-resizer-horizontal { display: none; }", narrow, StringComparison.Ordinal);
    }

    [Fact]
    public void The_project_folder_function_editor_scrolls_inside_its_clipped_editor_host()
    {
        // The host clips overflow and the project IDE wrapper that once made the function editor scroll no longer exists, so a live
        // rule must hand the host a scroll container; otherwise the mouse wheel cannot reach the canvas below the interface section.
        Assert.Matches(new Regex(@"\.vaw-folder-workflow-editor:has\(> \.vaw-function-editor\)\s*\{[^}]*overflow:\s*auto", RegexOptions.None, TimeSpan.FromSeconds(2)), Polish);
    }

    [Fact]
    public void Function_interface_port_rows_wrap_instead_of_overflowing_a_narrow_section()
    {
        // At 1024 px the two interface sections are about 15 rem wide; a fixed three-track grid pushed Remove and Add past the section edge.
        var css = File.ReadAllText(Path.Combine(StudioRoot, "wwwroot", "studio.css"));

        Assert.Matches(new Regex(@"\.vaw-function-port, \.vaw-function-add-port\s*\{[^}]*display:\s*flex;[^}]*flex-wrap:\s*wrap", RegexOptions.None, TimeSpan.FromSeconds(2)), css);
    }

    [Fact]
    public void Splitters_keep_an_eight_pixel_look_with_a_twenty_four_pixel_hit_area()
    {
        var css = File.ReadAllText(Path.Combine(BlazorRoot, "wwwroot", "workflow.css"));

        Assert.Contains(".vaw-pane-resizer-horizontal::after { inset-block: 0; inset-inline: calc(50% - 12px); }", css, StringComparison.Ordinal);
        Assert.Contains(".vaw-pane-resizer-vertical::after { inset-inline: 0; inset-block: calc(50% - 12px); }", css, StringComparison.Ordinal);
    }

    private static string Polish => File.ReadAllText(Path.Combine(StudioRoot, "wwwroot", "studio-theme-polish.css"));

    /// <summary>Bodies of every top-level block that starts with the header, brace-matched.</summary>
    private static List<string> MediaBlocks(string css, string header)
    {
        var bodies = new List<string>();
        for (var start = css.IndexOf(header + " {", StringComparison.Ordinal); start >= 0; start = css.IndexOf(header + " {", start + 1, StringComparison.Ordinal))
        {
            var open = css.IndexOf('{', start);
            var depth = 0;
            for (var i = open; i < css.Length; i++)
            {
                if (css[i] == '{') depth++;
                else if (css[i] == '}' && --depth == 0) { bodies.Add(css[open..i]); break; }
            }
        }
        Assert.NotEmpty(bodies);
        return bodies;
    }

    private static string StudioRoot => Path.Combine(RepositoryRoot, "src", "VisualAgentWorkflow.Studio");
    private static string BlazorRoot => Path.Combine(RepositoryRoot, "src", "VisualAgentWorkflow.Blazor");

    private static string RepositoryRoot
    {
        get
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && root.GetFiles("*.slnx").Length == 0) root = root.Parent;
            return root?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }

    [GeneratedRegex(@"\.vaw-canvas-viewport\s*\{[^}]*min-block-size:\s*15rem")]
    private static partial Regex CanvasMinimum();

    [GeneratedRegex(@"\.vaw-designer-fields[^{]*\{[^}]*overflow-y:\s*auto")]
    private static partial Regex ScrollContainer();

    [GeneratedRegex(@"\.vaw-pane-resizer-horizontal\s*\{\s*display:\s*none")]
    private static partial Regex HiddenHorizontalSplitter();
}
