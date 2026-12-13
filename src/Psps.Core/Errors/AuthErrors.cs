namespace Psps.Core.Errors;

public sealed class UnauthorizedException(string message) : PspsException("Unauthorized", message);

public sealed class ForbiddenException(string message) : PspsException("Forbidden", message);
