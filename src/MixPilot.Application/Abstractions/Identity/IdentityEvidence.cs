namespace MixPilot.Application.Abstractions.Identity;

// What the validated bearer token (or the Development/test identity) proves about the caller. EmailVerified comes from the identity
// provider's signed claim, never from the request body.
public sealed record IdentityEvidence(string? Issuer, string? Subject, bool EmailVerified);
