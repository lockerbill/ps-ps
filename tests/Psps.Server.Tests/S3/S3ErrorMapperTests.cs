using FluentAssertions;
using Microsoft.Data.Sqlite;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Server.Api.S3;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Tests.S3;

/// <summary>One row per line of the M5 error-mapping table: every exception the Core services and the
/// adapters can raise has a fixed S3 status and <c>Code</c> (FS §14.3, §15).</summary>
public sealed class S3ErrorMapperTests
{
    public static TheoryData<Exception, int, string> Rows() => new()
    {
        { new NotFoundException("gone"), 404, "NoSuchKey" },
        { new BlobNotFoundException("gone"), 404, "NoSuchKey" },
        { new InvalidPathException("TooLong", "too long"), 400, "KeyTooLongError" },
        { new InvalidPathException("InvalidVolumeName", "bad bucket"), 400, "InvalidBucketName" },
        { new InvalidPathException("Control", "bad name"), 400, "InvalidArgument" },
        { new AlreadyExistsException("exists"), 409, "BucketAlreadyExists" },
        { new ConflictException("not empty"), 409, "BucketNotEmpty" },
        { new JobConflictException("locked by job j_1"), 409, "OperationAborted" },
        { new PreconditionFailedException("no"), 412, "PreconditionFailed" },
        { new ChecksumMismatchException("bad"), 400, "BadDigest" },
        { new LengthRequiredException("need length"), 411, "MissingContentLength" },
        { new PartOutOfOrderException(3), 503, "SlowDown" },
        { new InvalidPartException("bad part"), 400, "InvalidPart" },
        { new UploadExpiredException("gone"), 404, "NoSuchUpload" },
        { new UploadCorruptedException("torn"), 404, "NoSuchUpload" },
        { new ValidationException("nope"), 400, "InvalidArgument" },
        { new InsufficientStorageException("no room"), 503, "ServiceUnavailable" },
        { new PartitionUnavailableException("p1", "down"), 503, "ServiceUnavailable" },
        { new StorageUnavailableException("s3", "down"), 503, "ServiceUnavailable" },
        { new StorageRateLimitedException("s3", "slow down"), 503, "SlowDown" },
        { new StorageConflictException("dropbox", "only by case"), 409, "OperationAborted" },
        { new PartitionReadOnlyException("read only"), 403, "AccessDenied" },
        { new RangeNotSatisfiableException("bad range"), 416, "InvalidRange" },
        { new UnauthorizedException("no"), 403, "AccessDenied" },
        { new ForbiddenException("no"), 403, "AccessDenied" },
        { new StorageNotFoundException("s3", "missing"), 404, "NoSuchKey" },
        { new S3ProtocolException("InvalidChunkSignature", "bad chunk"), 403, "SignatureDoesNotMatch" },
        { new S3ProtocolException("IncompleteBody", "short"), 400, "IncompleteBody" },
        { new StorageException("s3", "provider blew up"), 502, "InternalError" },
        { new InvalidOperationException("boom"), 500, "InternalError" },

        // DS §4 / ADR-0035: an index write still busy after the busy timeout — bare, or wrapped the way EF
        // Core's SaveChanges wraps it — is SlowDown; any other SQLite failure is still a 500.
        { new SqliteException("database is locked", 5), 503, "SlowDown" },
        { new InvalidOperationException("save failed", new SqliteException("database table is locked", 6)), 503, "SlowDown" },
        { new SqliteException("constraint failed", 19), 500, "InternalError" },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void Map_gives_the_table_status_and_code(Exception exception, int status, string code)
    {
        var mapped = S3ErrorMapper.Map(exception, "/photos/a.jpg");

        mapped.Status.Should().Be(status);
        mapped.Code.Should().Be(code);
        mapped.Resource.Should().Be("/photos/a.jpg");
    }

    [Fact]
    public void A_missing_bucket_is_NoSuchBucket_rather_than_NoSuchKey()
    {
        S3ErrorMapper.Map(new NotFoundException("gone"), "/photos").Code.Should().Be("NoSuchBucket");
    }

    [Fact]
    public void A_bad_name_on_a_bucket_resource_is_InvalidBucketName()
    {
        S3ErrorMapper.Map(new InvalidPathException("Reserved", "reserved"), "/v1").Code.Should().Be("InvalidBucketName");
    }

    [Fact]
    public void An_S3Exception_is_passed_through_untouched()
    {
        var original = new S3Exception(501, "NotImplemented", "not yet", "/photos");

        S3ErrorMapper.Map(original, "/other").Should().BeSameAs(original);
    }

    [Fact]
    public void A_provider_failure_never_leaks_the_provider_message()
    {
        var mapped = S3ErrorMapper.Map(new StorageException("s3", "/srv/secret/path exploded"), null);

        mapped.Message.Should().Be("provider error");
        mapped.Message.Should().NotContain("secret");
    }

    [Fact]
    public void An_out_of_room_placement_failure_says_InsufficientStorage_in_its_message()
    {
        var mapped = S3ErrorMapper.Map(new InsufficientStorageException("no partition can take 5 GiB"), null);

        mapped.Message.Should().Be("InsufficientStorage: no partition can take 5 GiB");
    }

    [Fact]
    public void A_validation_message_is_passed_through_so_the_client_can_act_on_it()
    {
        S3ErrorMapper.Map(new ValidationException("maxKeys must be <= 1000"), null).Message
            .Should().Be("maxKeys must be <= 1000");
    }

    [Fact]
    public void An_unmapped_exception_never_leaks_its_message()
    {
        var mapped = S3ErrorMapper.Map(new InvalidOperationException("connection string is user=root"), null);

        mapped.Message.Should().Be("We encountered an internal error. Please try again.");
    }
}
