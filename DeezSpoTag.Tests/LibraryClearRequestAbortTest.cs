using System.Threading;
using DeezSpoTag.Web.Controllers.Api;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class LibraryClearRequestAbortTest
{
    [Fact]
    public void ConfirmedFullClearSurvivesBrowserDisconnect()
    {
        using var request = new CancellationTokenSource();
        request.Cancel();

        var clearToken = LibraryMaintenanceApiController.SelectClearCancellationToken(null, request.Token);

        Assert.False(clearToken.IsCancellationRequested);
        Assert.Equal(CancellationToken.None, clearToken);
    }

    [Fact]
    public void FolderScopedClearRemainsRequestCancellable()
    {
        using var request = new CancellationTokenSource();
        request.Cancel();

        var clearToken = LibraryMaintenanceApiController.SelectClearCancellationToken(42, request.Token);

        Assert.True(clearToken.IsCancellationRequested);
        Assert.Equal(request.Token, clearToken);
    }
}
