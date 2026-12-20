namespace Convy.API.Endpoints;

public sealed class ShoppingListWriteFilter : IEndpointFilter
{
    // One API instance serves both mobile and MCP. Bound memory even for unknown list IDs.
    // Enter before the MCP transaction takes its snapshot and release after commit.
    private readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var listId = context.GetArgument<Guid>(0);
        var gate = _gates[(uint)listId.GetHashCode() % _gates.Length];
        await gate.WaitAsync(context.HttpContext.RequestAborted);
        try
        {
            return await next(context);
        }
        finally
        {
            gate.Release();
        }
    }
}
