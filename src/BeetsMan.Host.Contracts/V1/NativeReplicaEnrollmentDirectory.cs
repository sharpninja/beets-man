using System.Collections.Immutable;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the authenticated local role that can review a Registered native approval.</summary>
public enum NativeReplicaEnrollmentRole { Desktop = 1, Operator = 2 }

/// <summary>Returns only verified offers belonging to the authenticated actor and the next revision within that visible scope.</summary>
/// <remarks>For each review, match the actor to the recipient or managing operator in its exact terms before presenting an approval action.</remarks>
public sealed record NativeReplicaEnrollmentDirectory(Guid LibraryId, Guid ActorInstanceId, NativeReplicaEnrollmentRole Role,
    ImmutableArray<NativeReplicaEnrollmentSnapshot> Agreements, long? NextScopeRevision);
