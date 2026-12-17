# patina (command line)

Patina's command-line tools. Not packaged yet; run it from source:

```shell
dotnet run --project src/Patina.Cli -- manifest --help
```

## What's in it

- **`patina manifest` (experimental):** drafts an ownership manifest (`*.patina.txt`) for a compiled library from its
  IL, for libraries that don't carry Patina attributes. Every line is an inference with its evidence after `#`: review
  it before you rely on it.

  ```shell
  patina manifest -o:MyLib.patina.txt bin/Release/net8.0/MyLib.dll
  ```

The command line is built on [CShell](https://github.com/tomlm/CShell)'s `Cli`.

## Documentation

- [Drafting a manifest](https://github.com/tomlm/Patina.NET/blob/main/docs/Manifest.md#drafting-a-manifest-patina-manifest-experimental): what it infers, options, and limits
- [Ownership manifest](https://github.com/tomlm/Patina.NET/blob/main/docs/Manifest.md): the format, and shipping a manifest with a library
