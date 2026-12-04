using Microsoft.AspNetCore.Http;
using VisualAgentWorkflow.Core;

namespace VisualAgentWorkflow.Hosting;

/// <summary>Shared behavior of the JSON run-list routes whose body is a plain array. Existing clients keep that shape; runs
/// this build cannot read are omitted and their count is reported additively in the <see cref="SkippedHeader"/> response header.
/// Clients without <see cref="IWorkflowRunListingClient"/> keep the strict all-or-nothing list and send no header.</summary>
public static class WorkflowRunListingHttp
{
    public const string SkippedHeader = "X-Skipped-Runs";

    public static async Task<IResult> OkAsync<T>(IWorkflowClient client, HttpResponse response, Func<RunSnapshot, T> project)
    {
        if (client is not IWorkflowRunListingClient listing)
            return Results.Ok((await client.ListRunsAsync()).Select(project).ToList());
        var readable = await listing.ListReadableRunsAsync();
        response.Headers[SkippedHeader] = readable.Skipped.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Ok(readable.Runs.Select(project).ToList());
    }
}
