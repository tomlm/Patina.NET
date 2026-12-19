[![NuGet](https://img.shields.io/nuget/v/Patina.Annotations.svg)](https://www.nuget.org/packages/Patina.Annotations)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.Annotations (retired)

> [!WARNING]
> **Obsolete: remove this reference.** [Patina.NET](https://www.nuget.org/packages/Patina.NET) 4.0 writes the
> ownership attributes and the `Own` helper into your project, with no package dependency.

This is the final release. It has the same types as 3.x, so nothing that uses them breaks, and it warns at build time
(PATINA001) until the reference is removed.

To move off it:

1. Remove the `Patina.Annotations` package reference.
2. Add [Patina.NET](https://www.nuget.org/packages/Patina.NET) if you don't have it. It is a development dependency, so
   nothing of it reaches your package or your consumers. To keep only the annotations, with no analysis of your own
   code, set `<PatinaAnalyze>false</PatinaAnalyze>`.

Your code doesn't change: the attributes and `Own` keep their names, in the `Patina` namespace. A library's
`[Owns]` and `[return: Owned]` still reach its consumers, who get them checked when they use Patina.NET.

- [Where the attributes come from](https://github.com/tomlm/Patina.NET/blob/main/docs/Annotations.md#where-the-attributes-come-from)
- [Patina.NET](https://github.com/tomlm/Patina.NET): the analyzer and full documentation
