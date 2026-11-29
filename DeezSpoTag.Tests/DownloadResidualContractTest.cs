using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class DownloadResidualContractTest
{
    [Fact]
    public void QueueMutationApis_AreBoundedAndKeepCancellationTokensLast()
    {
        AssertBoundedTokenLastMethods(typeof(DownloadQueueRepository), "ScheduleRetryAsync");
        AssertBoundedTokenLastMethods(typeof(DownloadQueueRepository), "RequeueAsync");
        AssertBoundedTokenLastMethods(typeof(DownloadQueueRepository), "GetFailedForVerificationRetryAsync");
        AssertBoundedTokenLastMethods(typeof(DownloadRetryScheduler), "ScheduleRetryAsync");
        AssertBoundedTokenLastMethods(typeof(DownloadRetryScheduler), "ClearAsync");
        AssertBoundedTokenLastMethods(typeof(DeezSpoTagApp), "RetryDownloadAsync");

        var retryMethods = MethodsNamed(typeof(DownloadQueueRepository), "ScheduleRetryAsync");
        var requestMethod = Assert.Single(retryMethods.Where(method =>
            method.GetParameters()[0].ParameterType == typeof(DownloadQueueRetryRequest)));
        Assert.Equal(2, requestMethod.GetParameters().Length);
    }

    [Fact]
    public void LifecycleFinalizationPersistence_UsesOneTypedContextAndTokenLast()
    {
        var checkpointType = RequiredType(typeof(EngineAudioPostDownloadHelper).Assembly,
            "DeezSpoTag.Services.Download.Shared.DownloadLifecycleCheckpoint");
        var method = Assert.Single(MethodsNamed(checkpointType, "PersistFinalizationFailureAsync"));
        var parameters = method.GetParameters();

        Assert.Equal(2, parameters.Length);
        Assert.Equal("DownloadFinalizationFailureContext", parameters[0].ParameterType.Name);
        Assert.Equal(typeof(CancellationToken), parameters[1].ParameterType);
    }

    [Fact]
    public void NotificationAndFallbackRecorders_UseTypedContexts()
    {
        var raise = Assert.Single(MethodsNamed(typeof(INotificationSink), "RaiseAsync"));
        Assert.Equal(typeof(System.Threading.Tasks.ValueTask), raise.ReturnType);
        Assert.Collection(raise.GetParameters(),
            p => Assert.Equal(typeof(NotificationRaiseContext), p.ParameterType),
            p => Assert.Equal(typeof(CancellationToken), p.ParameterType));
        Assert.Equal("Info", new NotificationRaiseContext("kind", "title", "body").Severity);

        var recorderType = RequiredType(typeof(FallbackFailureClassifier).Assembly,
            "DeezSpoTag.Services.Download.Fallback.FallbackAttemptRecorder");
        var record = Assert.Single(MethodsNamed(recorderType, "RecordCurrent"));
        var contextType = Assert.Single(record.GetParameters()).ParameterType;
        Assert.Equal("FallbackAttemptContext", contextType.Name);
        var constructors = contextType.GetConstructors(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.All(constructors, constructor => Assert.InRange(constructor.GetParameters().Length, 1, 7));
        Assert.Contains(constructors, constructor => constructor.GetParameters().Length == 4);
    }

    [Fact]
    public void LyricsSidecarFlags_UseThePluralTypeName()
    {
        var assembly = typeof(SidecarFetchActivity).Assembly;
        Assert.NotNull(assembly.GetType("DeezSpoTag.Services.Download.Shared.LyricsSidecarWorkKinds"));
        Assert.Null(assembly.GetType("DeezSpoTag.Services.Download.Shared.LyricsSidecarWorkKind"));
    }

    private static void AssertBoundedTokenLastMethods(Type type, string methodName)
    {
        var methods = MethodsNamed(type, methodName);
        Assert.NotEmpty(methods);
        Assert.All(methods, method =>
        {
            var parameters = method.GetParameters();
            Assert.InRange(parameters.Length, 1, 7);
            Assert.Equal(typeof(CancellationToken), parameters[^1].ParameterType);
        });
    }

    private static MethodInfo[] MethodsNamed(Type type, string methodName)
        => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Where(method => method.Name == methodName)
            .ToArray();

    private static Type RequiredType(Assembly assembly, string name)
        => assembly.GetType(name)
            ?? throw new InvalidOperationException($"Required type was not found: {name}");
}
