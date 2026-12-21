#requires -Version 7.6
using namespace System.Security.Cryptography
using namespace System.Text.Json

[CmdletBinding()]
param(
    [Parameter(Mandatory)][byte[]]$PrincipalsBytes,
    [Parameter(Mandatory)][byte[]]$GovernanceBytes,
    [Parameter(Mandatory)][byte[]]$SignersBytes,
    [Parameter(Mandatory)][string]$ApprovedGovernancePin,
    [Parameter(Mandatory)][string]$WitnessPin
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-PolicyObject([byte[]]$Bytes, [string[]]$Fields) {
    $options = [JsonDocumentOptions]::new()
    $options.MaxDepth = 32
    $options.AllowDuplicateProperties = $false
    $document = [JsonDocument]::Parse([ReadOnlyMemory[byte]]::new($Bytes), $options)
    try {
        $element = $document.RootElement
        $names = @($element.EnumerateObject() | ForEach-Object Name)
        if ($names.Count -ne $Fields.Count) { throw 'Incorrect policy field count.' }
        foreach ($name in $Fields) {
            if ($element.GetProperty($name).ValueKind -eq [JsonValueKind]::Null) { throw "Missing $name." }
        }
        return $element.Clone()
    } finally { $document.Dispose() }
}

function Get-PolicyDigest([byte[]]$Data) {
    return [Convert]::ToHexStringLower([SHA256]::HashData($Data))
}

function Assert-PolicyPin([string]$Pin) {
    if ($Pin -cnotmatch '\A[0-9a-f]{64}\z' -or $Pin -eq ('0' * 64)) { throw 'Invalid policy SHA-256.' }
}

function New-PolicyVerifier([byte[]]$Key) {
    if ($Key.Length -lt 1 -or $Key.Length -gt 1024) { throw 'Invalid policy SPKI size.' }
    $verifier = [ECDsa]::Create()
    try {
        [int]$used = 0
        $verifier.ImportSubjectPublicKeyInfo($Key, [ref]$used)
        if ($used -ne $Key.Length -or $verifier.ExportParameters($false).Curve.Oid.Value -ne '1.2.840.10045.3.1.7' -or
            [Convert]::ToBase64String($verifier.ExportSubjectPublicKeyInfo()) -cne [Convert]::ToBase64String($Key)) {
            throw 'Expected canonical P-256 SPKI.'
        }
        return $verifier
    } catch { $verifier.Dispose(); throw }
}

$principals = Read-PolicyObject $PrincipalsBytes ('schema issuerSid hostSid brokerSid controllerPublicKey observerPublicKey hostAssemblySha256 deployment inbox nonceRoot workerSid'.Split(' '))
$approval = Read-PolicyObject $GovernanceBytes ('schema bridgeCommit coreCommit keySha256 publicKey statementSha256 statement signature'.Split(' '))
$signers = Read-PolicyObject $SignersBytes ('schema controllerSid observerSid controllerKey observerKey controlRoot controlSourceSid witnessRoot witnessSourceSid'.Split(' '))
foreach ($keyName in 'controllerKey','observerKey') {
    if ($signers.GetProperty($keyName).GetString() -cnotmatch '\A[A-Za-z0-9_.-]{1,128}\z') { throw 'Invalid signer key name.' }
}
Assert-PolicyPin $ApprovedGovernancePin
Assert-PolicyPin $WitnessPin
Assert-PolicyPin $principals.GetProperty('hostAssemblySha256').GetString()
$deployment = $principals.GetProperty('deployment')
foreach ($field in 'assemblySha256','coreLibSha256','processImageSha256') {
    Assert-PolicyPin $deployment.GetProperty($field).GetString()
}
if ([guid]::Empty -eq $deployment.GetProperty('assemblyMvid').GetGuid()) { throw 'Missing assembly identity.' }
foreach ($field in 'assemblyFullName','runtimeVersion','processArchitecture') {
    if ([string]::IsNullOrWhiteSpace($deployment.GetProperty($field).GetString())) { throw "Missing $field." }
}
$pins = @($ApprovedGovernancePin, $WitnessPin)
foreach ($field in 'controllerPublicKey','observerPublicKey') {
    $key = $principals.GetProperty($field).GetBytesFromBase64()
    (New-PolicyVerifier $key).Dispose()
    $pins += Get-PolicyDigest $key
}
if (($pins | Select-Object -Unique).Count -ne 4) { throw 'Expected independent signing roles.' }
$spki = $approval.GetProperty('publicKey').GetBytesFromBase64()
$statement = $approval.GetProperty('statement').GetBytesFromBase64()
$signature = $approval.GetProperty('signature').GetBytesFromBase64()
if ($statement.Length -lt 1 -or $statement.Length -gt 32768 -or $signature.Length -ne 64 -or
    (Get-PolicyDigest $spki) -cne $ApprovedGovernancePin -or
    $approval.GetProperty('keySha256').GetString() -cne $ApprovedGovernancePin -or
    (Get-PolicyDigest $statement) -cne $approval.GetProperty('statementSha256').GetString()) {
    throw 'Governance input differs from its approval.'
}
$verifier = New-PolicyVerifier $spki
try {
    if (!$verifier.VerifyData($statement, $signature, [HashAlgorithmName]::SHA256, [DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)) {
        throw 'Invalid deployment signature.'
    }
} finally { $verifier.Dispose() }
# Nullable scalar/transition properties remain subject to VerifyProtectedDeployment at issuance.
$options = [JsonDocumentOptions]::new()
$options.MaxDepth = 8
$options.AllowDuplicateProperties = $false
$doc = [JsonDocument]::Parse([ReadOnlyMemory[byte]]::new($statement), $options)
try {
    $body = $doc.RootElement
    if ($body.GetProperty('schema').GetString() -cne 'hardwarebridge/protected-deployment/v1' -or
        $body.GetProperty('bridgeRef').GetString() -cne 'refs/heads/master' -or
        !$body.GetProperty('refProtected').GetBoolean()) { throw 'Unapproved deployment ref.' }
    foreach ($field in 'coreCommit','bridgeCommit') {
        $commit = $body.GetProperty($field).GetString()
        if ($commit -cnotmatch '\A[0-9a-f]{40}\z' -or $commit -eq ('0' * 40) -or
            $commit -cne $approval.GetProperty($field).GetString()) { throw "Unbound $field." }
    }
    foreach ($field in 'manifestSha256','selectionSha256','sdkDirectoriesSha256','invocationSha256') {
        Assert-PolicyPin $body.GetProperty($field).GetString()
    }
} finally { $doc.Dispose() }
