using DevTools.Core.Constraints;
using DevTools.Core.Model;
using DevTools.Core.Versioning;

namespace DevTools.Scan.Parsers;

/// <summary>
/// Shared representative-version conflict rule for advisory declarations such as CI installs
/// and container base images. Two constraints conflict when neither accepts the other's
/// representative version (its pin, or its lower bound). Anything that is not a plain pin or
/// range says nothing definite, so it never conflicts.
/// </summary>
internal static class DriftComparison
{
    public static bool Conflicts(Constraint a, Constraint b, ToolKind tool)
    {
        var left = Representative(a);
        var right = Representative(b);
        if (left is null || right is null) return false;

        return !a.Satisfies(right, tool) && !b.Satisfies(left, tool);
    }

    private static VersionNumber? Representative(Constraint constraint) => constraint.Kind switch
    {
        ConstraintKind.Exact => constraint.Exact,
        ConstraintKind.Range => constraint.Min,
        _ => null
    };
}
