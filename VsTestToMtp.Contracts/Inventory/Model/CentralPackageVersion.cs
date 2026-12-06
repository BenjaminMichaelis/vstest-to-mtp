namespace VsTestToMtp.Inventory;

/// <summary>A central <c>PackageVersion</c> in effect for a target framework, whether or not the project references the package.</summary>
/// <param name="Definition">Where the version is declared.</param>
public sealed record CentralPackageVersion(string Name, string Version, Provenance Definition);
