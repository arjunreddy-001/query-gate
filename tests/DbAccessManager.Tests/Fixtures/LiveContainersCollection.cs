using Xunit;

namespace DbAccessManager.Tests.Fixtures;

[CollectionDefinition(Name)]
public sealed class LiveContainersCollection : ICollectionFixture<MultiEngineContainerFixture>
{
    public const string Name = "LiveContainers";
}
