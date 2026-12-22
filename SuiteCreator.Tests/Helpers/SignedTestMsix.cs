using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SuiteCreator.Tests.Helpers;

/// <summary>Makes installable MSIX packages with the Windows SDK, signed by a certificate this machine trusts until disposed.</summary>
internal sealed class SignedTestMsix : IDisposable
{
    private const string Publisher = "CN=SuiteCreator CI Test";
    private readonly TempDir _dir = new();
    private readonly string _pfxPath;
    private readonly X509Certificate2 _trusted;

    public SignedTestMsix()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new(Publisher, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3")], true)); // Code signing
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        _pfxPath = Path.Combine(_dir.Path, "test.pfx");
        File.WriteAllBytes(_pfxPath, certificate.Export(X509ContentType.Pfx, "test"));
        _trusted = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
        UseTrustedPeople(store => store.Add(_trusted));
    }

    public string Create(string version)
    {
        string content = Path.Combine(_dir.Path, version);
        Directory.CreateDirectory(content);
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(content, "app.exe"));
        using (Bitmap logo = new(150, 150))
            logo.Save(Path.Combine(content, "logo.png"), ImageFormat.Png);
        File.WriteAllText(Path.Combine(content, "AppxManifest.xml"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                     xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
                     xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
                     IgnorableNamespaces="uap rescap">
              <Identity Name="SuiteCreator.CiTest" Publisher="{Publisher}" Version="{version}" ProcessorArchitecture="x64" />
              <Properties>
                <DisplayName>SuiteCreator CI Test</DisplayName>
                <PublisherDisplayName>SuiteCreator</PublisherDisplayName>
                <Logo>logo.png</Logo>
              </Properties>
              <Dependencies>
                <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.17763.0" MaxVersionTested="10.0.22621.0" />
              </Dependencies>
              <Resources><Resource Language="en-us" /></Resources>
              <Applications>
                <Application Id="App" Executable="app.exe" EntryPoint="Windows.FullTrustApplication">
                  <uap:VisualElements DisplayName="SuiteCreator CI Test" Description="Test" BackgroundColor="transparent"
                                      Square150x150Logo="logo.png" Square44x44Logo="logo.png" />
                </Application>
              </Applications>
              <Capabilities><rescap:Capability Name="runFullTrust" /></Capabilities>
            </Package>
            """);

        string msix = Path.Combine(_dir.Path, $"CiTest-{version}.msix");
        RunSdkTool("makeappx.exe", $"pack /o /d \"{content}\" /p \"{msix}\"");
        RunSdkTool("signtool.exe", $"sign /fd SHA256 /f \"{_pfxPath}\" /p test \"{msix}\"");
        return msix;
    }

    private static void RunSdkTool(string name, string arguments)
    {
        string bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Windows Kits\10\bin");
        string tool = Directory.GetDirectories(bin, "10.*")
            .Select(d => Path.Combine(d, "x64", name))
            .Where(File.Exists)
            .OrderDescending()
            .First();
        using Process process = Process.Start(new ProcessStartInfo(tool, arguments) { RedirectStandardOutput = true, UseShellExecute = false })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{name} failed: {output}");
    }

    private static void UseTrustedPeople(Action<X509Store> action)
    {
        using X509Store store = new(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        action(store);
    }

    public void Dispose()
    {
        UseTrustedPeople(store => store.Remove(_trusted));
        _trusted.Dispose();
        _dir.Dispose();
    }
}
