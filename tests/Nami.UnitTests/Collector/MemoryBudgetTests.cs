using Nami.Collector.Storage;

namespace Nami.UnitTests.Collector;

[TestClass]
[TestCategory("Fast")]
public sealed class MemoryBudgetTests
{
    [TestMethod]
    public void Resolve_ParsesDuckDbUnits_AndRejectsInvalidSyntax()
    {
        const long hostBytes = 8L * 1024 * 1024 * 1024;

        var mb = MemoryBudget.Resolve("256MB", cgroupLimitBytes: null, hostAvailableBytes: hostBytes);
        Assert.AreEqual("256MB", mb.EffectiveLiteral);
        Assert.IsFalse(mb.WasCapped);
        Assert.IsFalse(mb.AutoFromCgroup);

        var gib = MemoryBudget.Resolve("1GiB", cgroupLimitBytes: null, hostAvailableBytes: hostBytes);
        Assert.AreEqual("1GiB", gib.EffectiveLiteral);
        Assert.IsFalse(gib.WasCapped);

        var pct = MemoryBudget.Resolve("50%", cgroupLimitBytes: null, hostAvailableBytes: hostBytes);
        Assert.AreEqual("50%", pct.EffectiveLiteral);
        Assert.IsFalse(pct.WasCapped);

        foreach (var invalid in new[] { "not-a-size", "-10MB", "0MB", "101%", "12XB" })
            Assert.ThrowsExactly<ArgumentException>(() =>
                MemoryBudget.Resolve(invalid, cgroupLimitBytes: null, hostAvailableBytes: hostBytes));
    }

    [TestMethod]
    public void Resolve_CgroupLimit_AutoCapsUnsetWhenEnabled_AndPreservesDefaultWhenDisabled()
    {
        const long oneGiB = 1024L * 1024 * 1024;
        const long hostBytes = 16L * oneGiB;

        var disabled = MemoryBudget.Resolve(null, cgroupLimitBytes: oneGiB, hostAvailableBytes: hostBytes,
            applyCgroupDefault: false);
        Assert.IsNull(disabled.EffectiveLiteral);
        Assert.IsFalse(disabled.AutoFromCgroup);

        var enabled = MemoryBudget.Resolve(null, cgroupLimitBytes: oneGiB, hostAvailableBytes: hostBytes,
            applyCgroupDefault: true);
        Assert.AreEqual("768MiB", enabled.EffectiveLiteral);
        Assert.IsTrue(enabled.AutoFromCgroup);
        Assert.IsFalse(enabled.WasCapped);
        Assert.AreEqual(oneGiB, enabled.EffectiveAvailableBytes);

        var unconstrained = MemoryBudget.Resolve(null, cgroupLimitBytes: null, hostAvailableBytes: hostBytes,
            applyCgroupDefault: true);
        Assert.IsNull(unconstrained.EffectiveLiteral);
        Assert.IsFalse(unconstrained.AutoFromCgroup);
    }

    [TestMethod]
    public void Resolve_ConfiguredLimitExceedingHeadroom_CapsToSeventyFivePercent()
    {
        const long cgroupBytes = 1024L * 1024 * 1024; // 1 GiB
        const long hostBytes = 16L * 1024 * 1024 * 1024;

        var capped = MemoryBudget.Resolve("900MiB", cgroupLimitBytes: cgroupBytes, hostAvailableBytes: hostBytes);
        Assert.IsTrue(capped.WasCapped);
        Assert.AreEqual("768MiB", capped.EffectiveLiteral);
        Assert.AreEqual(cgroupBytes, capped.EffectiveAvailableBytes);

        var cappedPercent = MemoryBudget.Resolve("90%", cgroupLimitBytes: cgroupBytes, hostAvailableBytes: hostBytes);
        Assert.IsTrue(cappedPercent.WasCapped);
        Assert.AreEqual("768MiB", cappedPercent.EffectiveLiteral);
    }

    [TestMethod]
    public void TryReadCgroupLimitBytes_ReadsV2AndV1_IgnoresMaxAndUnlimitedSentinel()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nami-mem-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var v2 = Path.Combine(dir, "memory.max");
            var v1 = Path.Combine(dir, "memory.limit_in_bytes");

            File.WriteAllText(v2, "536870912\n");
            File.WriteAllText(v1, "1073741824\n");
            Assert.IsTrue(MemoryBudget.TryReadCgroupLimitBytes(v2, v1, out var fromV2));
            Assert.AreEqual(536_870_912L, fromV2);

            File.WriteAllText(v2, "max\n");
            Assert.IsTrue(MemoryBudget.TryReadCgroupLimitBytes(v2, v1, out var fallbackV1));
            Assert.AreEqual(1_073_741_824L, fallbackV1);

            File.WriteAllText(v1, "9223372036854771712\n");
            Assert.IsFalse(MemoryBudget.TryReadCgroupLimitBytes(v2, v1, out _));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
