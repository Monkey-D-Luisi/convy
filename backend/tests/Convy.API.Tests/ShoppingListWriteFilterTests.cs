using Convy.API.Endpoints;
using FluentAssertions;
using Microsoft.AspNetCore.Http;

namespace Convy.API.Tests;

public class ShoppingListWriteFilterTests
{
    [Fact]
    public async Task TwoPhonesWritingTheSameList_SecondReadSeesTheCommittedProduct()
    {
        var filter = new ShoppingListWriteFilter();
        var listId = Guid.NewGuid();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid? stored = null;
        var writes = 0;

        async ValueTask<object?> AddProduct(EndpointFilterInvocationContext context)
        {
            if (stored is not null)
                return stored;

            writes++;
            await release.Task;
            return stored = Guid.NewGuid();
        }

        var first = filter.InvokeAsync(EndpointFilterInvocationContext.Create(new DefaultHttpContext(), listId), AddProduct);
        var second = filter.InvokeAsync(EndpointFilterInvocationContext.Create(new DefaultHttpContext(), listId), AddProduct);
        release.SetResult();

        var results = await Task.WhenAll(first.AsTask(), second.AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        results[0].Should().Be(results[1]);
        writes.Should().Be(1);
    }

    [Fact]
    public async Task FailedWrite_ReleasesListForRetry()
    {
        var filter = new ShoppingListWriteFilter();
        var context = EndpointFilterInvocationContext.Create(new DefaultHttpContext(), Guid.NewGuid());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            filter.InvokeAsync(context, _ => throw new InvalidOperationException()).AsTask());

        var retry = filter.InvokeAsync(context, _ => ValueTask.FromResult<object?>(true));
        (await retry.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(true);
    }
}
