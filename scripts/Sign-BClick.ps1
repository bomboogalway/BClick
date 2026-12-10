<#
.SYNOPSIS
  Signs BClick executables and installer with Authenticode (SHA-256 + RFC 3161 timestamp).

.DESCRIPTION
  Supports two modes:
  1) Production Signing (for public distribution — removes "Unknown publisher" & SmartScreen warnings):
     Pass -Thumbprint <cert-thumbprint> (from Windows Cert Store / hardware token)
     or -PfxPath <path.pfx> -PfxPassword <password>.
  2) Local LAN Self-Signed Mode (-CreateSelfSigned):
     Creates a local "Bomboo Galway" code-signing certificate, signs BClick binaries,
     and exports BombooGalway-Root.cer so your own LAN PCs recognize "Verified publisher: Bomboo Galway".

.EXAMPLES
  # Sign with a trusted CA certificate in your Windows Certificate Store:
  .\scripts\Sign-BClick.ps1 -Thumbprint "YOUR_CERT_THUMBPRINT"

  # Sign with a .pfx certificate file:
  .\scripts\Sign-BClick.ps1 -PfxPath "C:\certs\BombooGalway.pfx" -PfxPassword "MyPassword"

  # Create & sign with a free self-signed cert for your own private LAN PCs:
  .\scripts\Sign-BClick.ps1 -CreateSelfSigned
#>
param(
    [string]$Thumbprint = "",
    [string]$PfxPath = "",
    [string]$PfxPassword = "",
    [switch]$CreateSelfSigned,
    [string]$TimestampUrl = "http://timestamp.digicert.com"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

$targets = @(
    "$root\publish\v2.4-standalone-x64\BClick.exe",
    "$root\publish\v2.4-standalone-x86\BClick.exe",
    "$root\publish\installer\BClick-Setup-v2.4.2.exe",
    "$root\publish\portable\BClick-Portable-v2.4.0-x64\BClick.exe",
    "$root\publish\portable\BClick-Portable-v2.4.0-x86\BClick.exe",
    "$root\publish\portable\BClick-Portable-v2.4.0-Universal\x64\BClick.exe",
    "$root\publish\portable\BClick-Portable-v2.4.0-Universal\x86\BClick.exe"
) | Where-Object { Test-Path $_ }

if ($targets.Count -eq 0) {
    Write-Error "No built BClick executables found under $root\publish."
    exit 1
}

$cert = $null

if ($CreateSelfSigned) {
    $existing = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.Subject -eq "CN=Bomboo Galway" } |
        Select-Object -First 1

    if ($null -eq $existing) {
        Write-Host "Creating self-signed Authenticode certificate for 'CN=Bomboo Galway'..."
        $existing = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject "CN=Bomboo Galway" `
            -FriendlyName "Bomboo Galway — BClick Code Signing (LAN)" `
            -KeyAlgorithm RSA `
            -KeyLength 2048 `
            -HashAlgorithm SHA256 `
            -NotAfter (Get-Date).AddYears(5) `
            -CertStoreLocation "Cert:\CurrentUser\My"
    }
    $cert = $existing

    $cerOut = "$root\publish\BombooGalway-LAN-Cert.cer"
    Export-Certificate -Cert $cert -FilePath $cerOut -Force | Out-Null
    Write-Host "Exported public certificate to: $cerOut"
    Write-Host "To trust on your LAN PCs (run as Administrator):"
    Write-Host "  Import-Certificate -FilePath `"$cerOut`" -CertStoreLocation Cert:\LocalMachine\Root"
    Write-Host "  Import-Certificate -FilePath `"$cerOut`" -CertStoreLocation Cert:\LocalMachine\TrustedPublisher"
}
elseif (-not [string]::IsNullOrWhiteSpace($PfxPath)) {
    $secPass = ConvertTo-SecureString -String $PfxPassword -AsPlainText -Force
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($PfxPath, $secPass)
}
elseif (-not [string]::IsNullOrWhiteSpace($Thumbprint)) {
    $clean = ($Thumbprint -replace '\s', '').ToUpperInvariant()
    $cert = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -CodeSigningCert -ErrorAction SilentlyContinue |
        Where-Object { $_.Thumbprint -eq $clean } |
        Select-Object -First 1
    if ($null -eq $cert) {
        Write-Error "Certificate with thumbprint '$clean' not found in CurrentUser\My or LocalMachine\My."
        exit 1
    }
}
else {
    Write-Host "Usage:"
    Write-Host "  .\scripts\Sign-BClick.ps1 -Thumbprint <YOUR_TRUSTED_CA_THUMBPRINT>"
    Write-Host "  .\scripts\Sign-BClick.ps1 -PfxPath <PATH.pfx> -PfxPassword <PASSWORD>"
    Write-Host "  .\scripts\Sign-BClick.ps1 -CreateSelfSigned"
    exit 0
}

foreach ($file in $targets) {
    Write-Host "Signing $file ..."
    $sig = Set-AuthenticodeSignature -FilePath $file -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $TimestampUrl
    if ($sig.Status -eq "HashMismatch" -or $sig.Status -eq "NotSigned") {
        Write-Error "Failed to sign $file : $($sig.StatusMessage)"
        exit 1
    }
    Write-Host "  -> $($sig.Status) ($($sig.SignerCertificate.Subject))"
}

Write-Host "`nAll $($targets.Count) file(s) signed successfully."
