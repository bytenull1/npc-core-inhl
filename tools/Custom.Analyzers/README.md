# Custom.Analyzers

The four plugins and their bundled preloaders load this Roslyn analyzer through a build-only
project reference. No game binaries are needed to build or test the analyzer. Each repository
includes the sources so independent checkouts work offline after NuGet restore.

| ID | Default | Checks |
| --- | --- | --- |
| CUST001 | Warning | Replace reflective access to a known member in an assembly marked by AssemblyPublicizer with direct access. |
| CUST002 | Warning | Replace property patterns on Unity objects with Unity equality checks before reading properties. |
| CUST003 | Suggestion | Remove nullable suppression or explain the guard near the suppression. |
| CUST004 | Warning | Replace reflective access to an otherwise accessible member with direct access. |

CUST001 and CUST004 check reads, writes and invocation through System.Reflection, Harmony
AccessTools and Traverse. They require a known type and constant member name. A metadata lookup
for a patch target, a dynamic type, an ambiguous overload or a member that cannot be accessed
directly is left alone. Assembly attribution uses IgnoresAccessChecksTo, so a member already
public in a publicized assembly also falls under CUST001. Review the target and exception
behavior before changing calls. There is no automatic rewrite.

CUST002 complements UNT0007, UNT0008, UNT0023 and UNT0029. Cache the object once if its
expression has side effects. Use Unity's == null or != null to handle destroyed objects.

CUST003 accepts a nearby line or block comment. One lifecycle comment can cover a contiguous
group of fields or properties initialized with null!. Reviewers still need to verify the guard.
The plugin repositories promote CUST003 to a warning during builds.

## Development

Edit the source in map-builder-inhl. From that repository, run the following commands with the
other three checkouts in sibling directories for synchronization.

```sh
dotnet test tools/AnalyzerChecks -c Release
dotnet pack tools/Custom.Analyzers -c Release
python tools/AnalyzerChecks/sync.py --write
python tools/AnalyzerChecks/sync.py
```

The final command checks parity without writing. Commit source updates together in each affected
repository. When consuming the NuGet package elsewhere, reference it with PrivateAssets="all"
and omit the analyzer project reference.
