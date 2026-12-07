using Aiursoft.StatHub.SDK.Models;

namespace Aiursoft.StatHub.Tests.UnitTests;

[TestClass]
public class ReactiveFlowTests
{
    [TestMethod]
    public async Task TestAgentReactiveSkeleton()
    {
        // 验证 Agent 构造函数中建立的骨架是否有效
        var agent = new Agent("test-id");
        
        var stat = new DstatResult("1 2 97 0 0 100M 200M 0 0 0 0 0 0 0.5 0.6 0.7");
        
        // 广播到 Stats 流
        await agent.Stats.BroadcastAsync(stat);

        // 验证分流器是否工作
        Assert.AreEqual(1, agent.CpuUsr.Stage);
        Assert.AreEqual(2, agent.CpuSys.Stage);
        Assert.AreEqual(97, agent.CpuIdl.Stage);
        Assert.AreEqual(100L * 1024 * 1024, agent.MemUsed.Stage);
    }
}
