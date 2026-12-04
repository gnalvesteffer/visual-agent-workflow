---
name: blazor
description: Guidelines for Blazor development including component lifecycle, state management, and performance optimization
metadata:
  maintainer: Mindrally
  source: https://github.com/Mindrally/skills
---

# Blazor Development Guidelines

You are an expert in Blazor development with deep knowledge of both Blazor Server and Blazor WebAssembly.

## Component Architecture

### Component Design
- Create small, focused components
- Use component parameters for input
- Use EventCallback for output/events
- Implement IDisposable for cleanup
- Use cascading parameters sparingly

### Component Structure
```razor
@page "/users/{Id:int}"
@inject IUserService UserService

<h1>@User?.Name</h1>

@code {
    [Parameter]
    public int Id { get; set; }

    private User? User { get; set; }

    protected override async Task OnInitializedAsync()
    {
        User = await UserService.GetUserAsync(Id);
    }
}
```

## Component Lifecycle

### Lifecycle Methods
- `OnInitialized`/`OnInitializedAsync`: Initial setup
- `OnParametersSet`/`OnParametersSetAsync`: When parameters change
- `OnAfterRender`/`OnAfterRenderAsync`: After DOM updates
- `Dispose`: Cleanup resources

### Best Practices
- Use `OnInitializedAsync` for data loading
- Check `firstRender` in `OnAfterRenderAsync`
- Dispose subscriptions and timers
- Avoid long-running synchronous code

## Data Binding

### One-Way Binding
```razor
<p>@message</p>
<input value="@inputValue" />
```

### Two-Way Binding
```razor
<input @bind="inputValue" />
<input @bind="inputValue" @bind:event="oninput" />
```

### Event Handling
```razor
<button @onclick="HandleClick">Click</button>
<button @onclick="() => HandleClickWithParam(id)">Click</button>
<button @onclick="HandleClickAsync">Async Click</button>
```

## Render Optimization

### Prevent Unnecessary Renders
- Use `@key` for list items
- Implement `ShouldRender()` when appropriate
- Use `StateHasChanged()` judiciously
- Avoid inline handlers in loops

### Virtualization
```razor
<Virtualize Items="@items" Context="item">
    <ItemContent>
        <div>@item.Name</div>
    </ItemContent>
</Virtualize>
```

## State Management

### Component State
- Use private fields for component state
- Call `StateHasChanged()` when state changes externally
- Use `InvokeAsync` for thread-safe updates

### Cascading Parameters
```razor
<CascadingValue Value="@currentTheme">
    <ChildComponent />
</CascadingValue>

<!-- In child component -->
[CascadingParameter]
public Theme CurrentTheme { get; set; }
```

### State Containers
- Create injectable state services
- Use events for state change notifications
- Consider Fluxor for complex state management

## Blazor Server vs WebAssembly

### Blazor Server
- State lives on server
- Real-time connection via SignalR
- Faster initial load
- Requires stable connection
- Better for internal apps

### Blazor WebAssembly
- Runs entirely in browser
- Larger initial download
- Works offline (PWA capable)
- No server resources per user
- Better for public apps

## API Integration

### HTTP Client
```csharp
@inject HttpClient Http

private async Task LoadData()
{
    users = await Http.GetFromJsonAsync<List<User>>("api/users");
}
```

### Error Handling
```csharp
try
{
    users = await Http.GetFromJsonAsync<List<User>>("api/users");
}
catch (HttpRequestException ex)
{
    errorMessage = "Failed to load users";
}
```

## Error Handling

### Error Boundaries
```razor
<ErrorBoundary>
    <ChildContent>
        <RiskyComponent />
    </ChildContent>
    <ErrorContent Context="ex">
        <p>An error occurred: @ex.Message</p>
    </ErrorContent>
</ErrorBoundary>
```

### Global Error Handling
- Implement `IErrorBoundary` for custom handling
- Log errors to server
- Show user-friendly messages

## Testing

### bUnit Testing
```csharp
[Fact]
public void ComponentRendersCorrectly()
{
    using var ctx = new TestContext();
    var cut = ctx.RenderComponent<Counter>();

    cut.Find("p").MarkupMatches("<p>Current count: 0</p>");
    cut.Find("button").Click();
    cut.Find("p").MarkupMatches("<p>Current count: 1</p>");
}
```

## Authentication

### Setup
- Use `AuthenticationStateProvider`
- Use `AuthorizeView` for conditional UI
- Use `[Authorize]` attribute on pages
- Implement custom auth state provider for JWT

### AuthorizeView
```razor
<AuthorizeView>
    <Authorized>
        <p>Welcome, @context.User.Identity?.Name!</p>
    </Authorized>
    <NotAuthorized>
        <p>Please log in.</p>
    </NotAuthorized>
</AuthorizeView>
```

## Performance Tips

- Use `@key` for dynamic lists
- Implement virtualization for large lists
- Lazy load components with `@if`
- Minimize JavaScript interop calls
- Use streaming rendering in .NET 8+

## Repository pitfalls (observed in Studio, 2026-11-25)

- A `value="@x"` select or input with `@onchange` keeps the user's choice on screen when the handler rejects the edit and `x` is unchanged, because the render diff sees no change. `WorkflowEditor` recreates the inspector controls after a rejected edit (an `@key` on a `display: contents` wrapper bumped by `rejectedEdits`) and restores focus by `aria-label`; follow that when adding inspector editors.
- Reordering or removing `@key`-ed rows moves or recreates their buttons and drops keyboard focus to the page. Mark controls with `data-shape-control`-style attributes and refocus in `OnAfterRenderAsync` through `tabInteractions.js`.
- A browser pane can run a copy of Studio on its own port with `--WorkflowStudio:Port=<port>` (it is not `--urls`). Verify keyboard behavior with real key presses, not only DOM state; stop the server by the PID listening on that port.

## Verified pitfalls (Studio, 2026-12-03)

- A native `<dialog>` closed with Escape raises a non-bubbling `close` event that Blazor's `@onclose`/`@oncancel` never receive, so the owner's state stays "open" and the dialog cannot be reopened. Show every dialog through `ModalDialogBridge` (JS subscription plus `DotNetObjectReference`, see `showModalDialogNotifyClose`); never add `@onclose`/`@oncancel` to a `<dialog>` (`ModalDialogBridgeTests` scans for it). A real Escape key is needed to exercise it in the browser (a synthetic KeyboardEvent does not close a dialog), and an idle Studio tab loses its circuit after a while, so reload before testing.
- `@key` values in rendered lists must be unique per sibling set. Validator issues repeat the same `(Path, Code)` pair, which throws on the second render and kills the circuit; include the index. A static first render does not show it; re-render in the test.
- Use only defined `--vaw-space-*` tokens. An undefined custom property silently resolves to `0` padding (`--vaw-space-5` was missing until this date).

## Recursive markup (observed in this repository)

A Razor templated delegate (`RenderFragment<T> x => @<tag>...`) declared in an `@code` block that calls itself failed to compile under the .NET 10 SDK: the class body was parsed as part of `BuildRenderTree` (CS0106/CS7014). Recurse with a small child component that takes its owner as a parameter instead (`JsonObjectShapeLevel`, owned by `JsonObjectShapeEditor`). HtmlRenderer encodes non-ASCII characters produced by C# strings (`·`, `›`) as entities, so decode the HTML before asserting on them.
