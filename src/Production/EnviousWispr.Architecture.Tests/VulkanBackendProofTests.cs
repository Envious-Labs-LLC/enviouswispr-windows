using EnviousWispr.ASR;

namespace EnviousWispr.Architecture.Tests;

/// <summary>Lines as whisper.cpp writes them when it chooses and starts a backend.</summary>
public sealed class VulkanBackendProofTests
{
    [Fact]
    public void ACardThatStartedCounts()
    {
        var proof = new VulkanBackendProof();
        proof.BeginTake();

        proof.Observe("whisper_backend_init_gpu: using Vulkan0 backend\n");

        Assert.True(proof.Ran);
    }

    [Theory]
    [InlineData("whisper_backend_init_gpu: no GPU found\n")]
    [InlineData("whisper_backend_init_gpu: failed to initialize Vulkan0 backend\n")]
    public void ACardThatDidNotStartNeverCounts(string failure)
    {
        var proof = new VulkanBackendProof();
        proof.BeginTake();

        proof.Observe("whisper_backend_init_gpu: using Vulkan0 backend\n");
        proof.Observe(failure);

        Assert.False(proof.Ran);
    }

    [Fact]
    public void SilenceIsNotProof()
    {
        var proof = new VulkanBackendProof();
        proof.BeginTake();

        proof.Observe("whisper_backend_init_gpu: using CPU backend\n");
        proof.Observe(null);

        Assert.False(proof.Ran);
    }
}
