namespace Orders.Tests;

public class InfrastructureTests
{
    [Fact]
    public void QueueAndConsumerHaveFiniteRetriesAndPartialBatchReporting()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "template.yaml")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var template = File.ReadAllText(Path.Combine(directory.FullName, "template.yaml"));
        var queue = template.Split("  OrdersQueue:")[1].Split("  OutboxPublisherFunction:")[0];
        var consumer = template.Split("  OrderConsumerFunction:")[1].Split("\nOutputs:")[0];
        Assert.Contains("VisibilityTimeout: 120", queue);
        Assert.Contains("deadLetterTargetArn: !GetAtt OrdersDeadLetterQueue.Arn", queue);
        Assert.Contains("maxReceiveCount: 3", queue);
        Assert.Contains("Queue: !GetAtt OrdersQueue.Arn", consumer);
        Assert.Contains("ReportBatchItemFailures", consumer);
        Assert.Contains("  OrdersDeadLetterQueue:\n    Type: AWS::SQS::Queue", template.Replace("\r\n", "\n"));
    }
}
