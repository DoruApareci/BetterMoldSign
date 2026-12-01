# Third-party components

The replacement uses .NET 11 shared frameworks and the direct NuGet packages below. Package versions and transitive integrity hashes are recorded in `packages.lock.json` files.

| Component | Version | License | Purpose |
| --- | --- | --- | --- |
| [io7.FreePDF](https://github.com/io7/FreePDF) | 7.14.1 | MIT | PDF serialization, supported PAdES subfilter and incremental append |
| [Pkcs11Interop.X509Store](https://github.com/Pkcs11Interop/Pkcs11Interop.X509Store) | 1.1.0 | Apache-2.0 | X.509/RSA adapter for direct PKCS#11 modules |
| [Pkcs11Interop](https://github.com/Pkcs11Interop/Pkcs11Interop) | 5.3.0, transitive | Apache-2.0 | PKCS#11 native ABI interoperability |
| [Microsoft.Data.Sqlite](https://learn.microsoft.com/dotnet/standard/data/sqlite/) | 11.0.0 | MIT; transitive SQLite notices apply | Portable configuration and artwork database |
| [Microsoft.WindowsAppSDK.WinUI, Runtime and DWrite](https://github.com/microsoft/WindowsAppSDK) | 2.7.0 | Microsoft package license files | Native WinUI 3 controls, runtime support and text rendering |

Preserve the included Microsoft license files and transitive notices when distributing. The normal sample PDF contains a short traditional Lorem ipsum passage sourced from [Lipsum](https://www.lipsum.com/); no runtime download is performed.

FreePDF's package repository commit is `8b270c0a4412abceeb1b2577658df0f1e54f777c`; its NuGet package SHA-256 is `17C7831207E2B544C1FE6679540193DDDC3C65D6C7271D23EEBD607C444CD4C6`. Its PDFsharp-compatible namespaces do not mean the project depends on current PDFsharp licensing.

The Apache-2.0 packages' repository commits are `7fb0545a21b3509068b6ed1ded27dae8db20fd33` and `dd551d5104d0a1ed06cea8b9988b86bd281b81cb` respectively. Preserve upstream license and notice files when distributing their binaries.

This repository does not distribute proprietary smart-card middleware. A controlled local build may include an explicitly supplied vendor module after its license and integrity have been reviewed; no such module is committed or published.
