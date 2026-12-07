using McpTasks.Durable.Storage.Contracts;

namespace McpTasks.Durable.Tests.Storage;

public sealed class StorageIdsTests
{
    // With 1 000 random ids, a random bit stays constant with probability 2^-999.
    private const int _samples = 1_000;

    [Fact]
    [Trait("Req", "STO-005")]
    public void NewTaskId_ManyCalls_NeverRepeats()
    {
        var ids = Enumerable.Range(0, _samples).Select(_ => StorageIds.NewTaskId()).ToHashSet();

        Assert.Equal(_samples, ids.Count);
    }

    [Fact]
    [Trait("Req", "STO-005")]
    public void NewTaskId_ManyCalls_VariesAll128Bits()
    {
        var seenSet = new byte[16];
        var seenClear = new byte[16];

        for (var sample = 0; sample < _samples; sample++)
        {
            var bytes = StorageIds.NewTaskId().ToByteArray();
            for (var i = 0; i < bytes.Length; i++)
            {
                seenSet[i] |= bytes[i];
                seenClear[i] |= (byte)~bytes[i];
            }
        }

        var everyBit = Enumerable.Repeat((byte)0xFF, 16).ToArray();
        Assert.Equal(everyBit, seenSet);
        Assert.Equal(everyBit, seenClear);
    }

    [Fact]
    [Trait("Req", "STO-005")]
    public void NewInstanceId_AnyCall_IsARandomUuid()
    {
        for (var sample = 0; sample < _samples; sample++)
        {
            var id = StorageIds.NewInstanceId();

            Assert.Equal(4, id.Version);
            Assert.InRange(id.Variant, 0x8, 0xB);
        }
    }

    [Fact]
    [Trait("Req", "STO-005")]
    public void NewInstanceId_ManyCalls_NeverRepeats()
    {
        var ids = Enumerable.Range(0, _samples).Select(_ => StorageIds.NewInstanceId()).ToHashSet();

        Assert.Equal(_samples, ids.Count);
    }
}
