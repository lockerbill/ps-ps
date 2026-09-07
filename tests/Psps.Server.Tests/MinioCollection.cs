using Psps.Adapters.Contract.S3;

namespace Psps.Server.Tests;

/// <summary>The same one-container-per-run MinIO fixture the adapter contract suite uses, made available to
/// the server and CLI tests. xUnit resolves a collection definition per assembly, so the attribute has to be
/// repeated here even though <see cref="MinioFixture"/> itself lives in the Contract assembly.</summary>
[CollectionDefinition("minio")]
public sealed class MinioCollection : ICollectionFixture<MinioFixture>;
