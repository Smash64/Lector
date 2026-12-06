# Windows x64 MSIX

Microsoft supports the Windows OCR API for packaged desktop apps. The MSIX launch gives LECTOR package identity. An unpackaged Windows OCR probe also recognized text on the Windows 11 development machine. [Windows OCR documentation](https://learn.microsoft.com/en-us/uwp/api/windows.media.ocr)

Use the Windows SDK x64 tools and the .NET SDK required by the project. From the repository root, create an unsigned package for inspecting its contents.

```powershell
.\scripts\publish-msix.ps1
```

To build a signed package, provide the thumbprint of a code-signing certificate with its private key in the current user's personal certificate store. The script uses the certificate's subject as the manifest publisher. [Microsoft MSIX signing guide](https://learn.microsoft.com/en-us/windows/msix/package/sign-app-package-using-signtool)

```powershell
.\scripts\publish-msix.ps1 -CertificateThumbprint <thumbprint> -PackageVersion 1.0.0.0
```

Packages go to `artifacts\publish\msix`. Use `-PublishDirectory` to package an existing Windows x64 publish, `-DotnetPath` to select a local SDK, and `-WindowsSdkBin` to select the directory containing MakeAppx and SignTool.

Install a signed package from a trusted publisher with `Add-AppxPackage -Path <package.msix>` and launch **LECTOR** from the Start menu. LECTOR uses the locally installed Windows OCR languages in either deployment. Back up the data directory before moving between standalone and packaged builds because Windows can use a package-specific local data location. [MSIX desktop application behavior](https://learn.microsoft.com/en-us/windows/msix/desktop/desktop-to-uwp-behind-the-scenes)
