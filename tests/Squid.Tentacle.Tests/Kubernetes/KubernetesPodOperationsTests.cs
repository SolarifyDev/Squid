using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Squid.Tentacle.Kubernetes;

namespace Squid.Tentacle.Tests.Kubernetes;

public class KubernetesPodOperationsTests
{
    private readonly Mock<IKubernetes> _client = new();
    private readonly Mock<ICoreV1Operations> _coreV1 = new();
    private readonly KubernetesPodOperations _ops;

    public KubernetesPodOperationsTests()
    {
        _client.Setup(c => c.CoreV1).Returns(_coreV1.Object);
        _ops = new KubernetesPodOperations(_client.Object);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public void RemovePodFinalizer_ConflictOrUnprocessableEntity_RereadsResourceVersionAndSucceedsOnSecondAttempt(HttpStatusCode statusCode)
    {
        var reads = 0;
        var patches = 0;
        var patchedPayloads = new List<string>();

        _coreV1.Setup(c => c.ReadNamespacedPodWithHttpMessagesAsync(
                "pod-1", "test-ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                reads++;
                return OkResponse(MakePod("pod-1", "uid-1", reads == 1 ? "10" : "11", KubernetesPodManager.ScriptStopEvidenceFinalizer));
            });

        _coreV1.Setup(c => c.PatchNamespacedPodWithHttpMessagesAsync(
                It.IsAny<V1Patch>(), "pod-1", "test-ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<bool?>(),
                It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((V1Patch body, string _, string _, string _, string _, string _, bool? _, bool? _, IReadOnlyDictionary<string, IReadOnlyList<string>> _, CancellationToken _) =>
            {
                patches++;
                patchedPayloads.Add(JsonSerializer.Serialize(body.Content));
                if (patches == 1)
                    throw CreateHttpOperationException(statusCode);
                return OkResponse(MakePod("pod-1", "uid-1", "12"));
            });

        var removed = _ops.RemovePodFinalizer("pod-1", "test-ns", "uid-1", KubernetesPodManager.ScriptStopEvidenceFinalizer);

        removed.ShouldBeTrue();
        reads.ShouldBe(2);
        patches.ShouldBe(2);
        patchedPayloads[0].ShouldContain("\"value\":\"10\"");
        patchedPayloads[1].ShouldContain("\"value\":\"11\"");
    }

    [Fact]
    public void RemovePodFinalizer_NotFoundOnInitialRead_ReturnsTrueCleanly()
    {
        _coreV1.Setup(c => c.ReadNamespacedPodWithHttpMessagesAsync(
                "pod-1", "test-ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(CreateHttpOperationException(HttpStatusCode.NotFound));

        _ops.RemovePodFinalizer("pod-1", "test-ns", "uid-1", KubernetesPodManager.ScriptStopEvidenceFinalizer).ShouldBeTrue();
        _coreV1.Verify(c => c.PatchNamespacedPodWithHttpMessagesAsync(
            It.IsAny<V1Patch>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<bool?>(),
            It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void RemovePodFinalizer_NotFoundOnReadAfterConflict_ReturnsTrueCleanly()
    {
        var reads = 0;
        _coreV1.Setup(c => c.ReadNamespacedPodWithHttpMessagesAsync(
                "pod-1", "test-ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                reads++;
                if (reads == 1)
                    return OkResponse(MakePod("pod-1", "uid-1", "10", KubernetesPodManager.ScriptStopEvidenceFinalizer));
                throw CreateHttpOperationException(HttpStatusCode.NotFound);
            });

        _coreV1.Setup(c => c.PatchNamespacedPodWithHttpMessagesAsync(
                It.IsAny<V1Patch>(), "pod-1", "test-ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<bool?>(),
                It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(CreateHttpOperationException(HttpStatusCode.UnprocessableEntity));

        _ops.RemovePodFinalizer("pod-1", "test-ns", "uid-1", KubernetesPodManager.ScriptStopEvidenceFinalizer).ShouldBeTrue();
        reads.ShouldBe(2);
    }

    [Fact]
    public void RemovePodFinalizer_FinalizerAlreadyAbsentOnRetry_ReturnsTrueWithoutRepatching()
    {
        var reads = 0;
        var patches = 0;
        _coreV1.Setup(c => c.ReadNamespacedPodWithHttpMessagesAsync(
                "pod-1", "test-ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                reads++;
                return reads == 1
                    ? OkResponse(MakePod("pod-1", "uid-1", "10", KubernetesPodManager.ScriptStopEvidenceFinalizer))
                    : OkResponse(MakePod("pod-1", "uid-1", "11"));
            });

        _coreV1.Setup(c => c.PatchNamespacedPodWithHttpMessagesAsync(
                It.IsAny<V1Patch>(), "pod-1", "test-ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<bool?>(),
                It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                patches++;
                throw CreateHttpOperationException(HttpStatusCode.Conflict);
            });

        _ops.RemovePodFinalizer("pod-1", "test-ns", "uid-1", KubernetesPodManager.ScriptStopEvidenceFinalizer).ShouldBeTrue();
        reads.ShouldBe(2);
        patches.ShouldBe(1);
    }

    [Fact]
    public void RemovePodFinalizer_UidMismatchOnRetry_ReturnsFalseWithoutRepatching()
    {
        var reads = 0;
        var patches = 0;
        _coreV1.Setup(c => c.ReadNamespacedPodWithHttpMessagesAsync(
                "pod-1", "test-ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                reads++;
                return reads == 1
                    ? OkResponse(MakePod("pod-1", "uid-1", "10", KubernetesPodManager.ScriptStopEvidenceFinalizer))
                    : OkResponse(MakePod("pod-1", "uid-replacement", "11", KubernetesPodManager.ScriptStopEvidenceFinalizer));
            });

        _coreV1.Setup(c => c.PatchNamespacedPodWithHttpMessagesAsync(
                It.IsAny<V1Patch>(), "pod-1", "test-ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<bool?>(),
                It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                patches++;
                throw CreateHttpOperationException(HttpStatusCode.UnprocessableEntity);
            });

        _ops.RemovePodFinalizer("pod-1", "test-ns", "uid-1", KubernetesPodManager.ScriptStopEvidenceFinalizer).ShouldBeFalse();
        reads.ShouldBe(2);
        patches.ShouldBe(1);
    }

    [Fact]
    public void RemovePodFinalizer_PersistentConflict_StopsAfterBoundedAttempts()
    {
        var patches = 0;
        _coreV1.Setup(c => c.ReadNamespacedPodWithHttpMessagesAsync(
                "pod-1", "test-ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => OkResponse(MakePod("pod-1", "uid-1", $"{patches + 1}", KubernetesPodManager.ScriptStopEvidenceFinalizer)));

        _coreV1.Setup(c => c.PatchNamespacedPodWithHttpMessagesAsync(
                It.IsAny<V1Patch>(), "pod-1", "test-ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<bool?>(),
                It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                patches++;
                throw CreateHttpOperationException(HttpStatusCode.UnprocessableEntity);
            });

        Should.Throw<HttpOperationException>(() =>
            _ops.RemovePodFinalizer("pod-1", "test-ns", "uid-1", KubernetesPodManager.ScriptStopEvidenceFinalizer));

        patches.ShouldBe(KubernetesPodOperations.FinalizerPatchMaxAttempts);
    }

    [Fact]
    public void RemovePodFinalizer_ForbiddenError_DoesNotRetry()
    {
        var patches = 0;
        _coreV1.Setup(c => c.ReadNamespacedPodWithHttpMessagesAsync(
                "pod-1", "test-ns", It.IsAny<bool?>(), It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => OkResponse(MakePod("pod-1", "uid-1", "10", KubernetesPodManager.ScriptStopEvidenceFinalizer)));

        _coreV1.Setup(c => c.PatchNamespacedPodWithHttpMessagesAsync(
                It.IsAny<V1Patch>(), "pod-1", "test-ns", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<bool?>(),
                It.IsAny<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                patches++;
                throw CreateHttpOperationException(HttpStatusCode.Forbidden);
            });

        Should.Throw<HttpOperationException>(() =>
            _ops.RemovePodFinalizer("pod-1", "test-ns", "uid-1", KubernetesPodManager.ScriptStopEvidenceFinalizer));

        patches.ShouldBe(1);
    }

    private static V1Pod MakePod(string name, string uid, string resourceVersion, params string[] finalizers)
        => new()
        {
            Metadata = new V1ObjectMeta
            {
                Name = name,
                Uid = uid,
                ResourceVersion = resourceVersion,
                Finalizers = new List<string>(finalizers)
            }
        };

    private static HttpOperationResponse<V1Pod> OkResponse(V1Pod pod)
        => new()
        {
            Body = pod,
            Response = new HttpResponseMessage(HttpStatusCode.OK)
        };

    private static HttpOperationException CreateHttpOperationException(HttpStatusCode statusCode)
        => new()
        {
            Response = new HttpResponseMessageWrapper(new HttpResponseMessage(statusCode), string.Empty)
        };
}
