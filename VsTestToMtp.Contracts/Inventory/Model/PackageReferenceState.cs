namespace VsTestToMtp.Inventory;

/// <summary>An evaluated <c>PackageReference</c> (or <c>GlobalPackageReference</c>) for one target framework.</summary>
/// <param name="Definition">Where the reference is declared.</param>
/// <param name="Modifiers"><c>Update</c>/<c>Remove</c> operations that also touched the reference.</param>
/// <param name="VersionDefinition">
/// Where the effective version is written: the reference itself, the central <c>PackageVersion</c>, or the property element a version
/// written as <c>$(Name)</c> takes its value from.
/// </param>
/// <remarks>
/// Members that are lists are compared by reference by the generated record equality, so do not rely on <c>==</c> or
/// <c>Equals</c> for this type; compare the serialized output or specific fields.
/// </remarks>
public sealed record PackageReferenceState(
    string Name,
    string? Version,
    PackageVersionSource VersionSource,
    bool IsGlobal,
    Provenance Definition,
    IReadOnlyList<Provenance> Modifiers,
    Provenance? VersionDefinition)
{
    /// <summary>
    /// The version as written when it is an MSBuild expression that does not come down to one literal in a project file (it combines
    /// properties, or uses one set from the environment or the command line); <see langword="null"/> otherwise. Such a version cannot be
    /// edited as a version.
    /// </summary>
    public string? VersionExpression { get; init; }
}
