namespace AccessDesk.Domain.Exceptions;

/// <summary>
/// Base exception for domain rule violations. Inherits from InvalidOperationException
/// so invariants are consistently classified as domain errors across callers.
/// </summary>
public class DomainException : InvalidOperationException
{
    public DomainException(string message) : base(message) { }
}

public class InvalidStateTransitionException : DomainException
{
    public InvalidStateTransitionException(string message) : base(message) { }
}

public class DomainAuthorizationException : DomainException
{
    public DomainAuthorizationException(string message) : base(message) { }
}
