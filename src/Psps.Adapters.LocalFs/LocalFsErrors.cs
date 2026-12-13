using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.LocalFs;

/// <summary>Maps BCL filesystem exceptions to <see cref="StorageException"/> subtypes per DS §5.4.
/// The single place every adapter method routes its filesystem calls through. <see cref="StorageException"/>
/// and <see cref="OperationCanceledException"/> pass through unchanged (plain <c>throw;</c>, so their
/// original stack trace is kept); everything else is translated into a new, more specific exception
/// wrapping the original as <see cref="Exception.InnerException"/>.</summary>
internal static class LocalFsErrors
{
    private const string Provider = "localfs";

    public static void Wrap(Action operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        try
        {
            operation();
        }
        catch (StorageException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new StorageAuthException(Provider, "access denied.", inner: ex);
        }
        catch (FileNotFoundException ex)
        {
            throw new StorageNotFoundException(Provider, ex.Message, inner: ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new StorageNotFoundException(Provider, ex.Message, inner: ex);
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            throw new StorageQuotaExceededException(Provider, "disk full.", inner: ex);
        }
        catch (IOException ex)
        {
            throw new StorageException(Provider, ex.Message, inner: ex);
        }
    }

    public static T Wrap<T>(Func<T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        try
        {
            return operation();
        }
        catch (StorageException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new StorageAuthException(Provider, "access denied.", inner: ex);
        }
        catch (FileNotFoundException ex)
        {
            throw new StorageNotFoundException(Provider, ex.Message, inner: ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new StorageNotFoundException(Provider, ex.Message, inner: ex);
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            throw new StorageQuotaExceededException(Provider, "disk full.", inner: ex);
        }
        catch (IOException ex)
        {
            throw new StorageException(Provider, ex.Message, inner: ex);
        }
    }

    public static async Task<T> WrapAsync<T>(Func<Task<T>> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);

        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (StorageException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new StorageAuthException(Provider, "access denied.", inner: ex);
        }
        catch (FileNotFoundException ex)
        {
            throw new StorageNotFoundException(Provider, ex.Message, inner: ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new StorageNotFoundException(Provider, ex.Message, inner: ex);
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            throw new StorageQuotaExceededException(Provider, "disk full.", inner: ex);
        }
        catch (IOException ex)
        {
            throw new StorageException(Provider, ex.Message, inner: ex);
        }
    }

    /// <summary>Windows reports disk-full IO errors as HResult 0x80070070 (ERROR_DISK_FULL) or
    /// 0x80070027 (ERROR_HANDLE_DISK_FULL); Unix surfaces the raw errno (28 == ENOSPC) instead.</summary>
    private static bool IsDiskFull(IOException ex)
    {
        const int ErrorDiskFull = unchecked((int)0x80070070);
        const int ErrorHandleDiskFull = unchecked((int)0x80070027);
        const int EnoSpc = 28;

        return ex.HResult is ErrorDiskFull or ErrorHandleDiskFull or EnoSpc;
    }
}
