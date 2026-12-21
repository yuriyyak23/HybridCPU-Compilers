#requires -Version 7.6
using namespace Microsoft.Win32
using namespace System.Security.AccessControl
using namespace System.Security.Principal
using namespace System.Text.Json

[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$PrincipalsPath,
    [Parameter(Mandatory)][string]$GovernancePath,
    [Parameter(Mandatory)][string]$SignersPath,
    [Parameter(Mandatory)][string]$GovernanceKeySha256,
    [Parameter(Mandatory)][guid]$AttemptId,
    [Parameter(Mandatory)][string]$CompilerWitnessKeySha256,
    [switch]$AdoptEmptyCircuitWeaveAncestors
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($AttemptId -eq [guid]::Empty) { throw 'Empty attempt ID.' }
if (![WindowsPrincipal]::new([WindowsIdentity]::GetCurrent()).IsInRole([WindowsBuiltInRole]::Administrator)) {
    throw 'Run this installer as an elevated administrator.'
}

function Read-BoundedBytes([string]$Path) {
    $file = [IO.File]::OpenRead((Get-Item -LiteralPath $Path -Force).FullName)
    try {
        if ($file.Length -lt 1 -or $file.Length -gt 65536) { throw 'Policy size outside 1..65536 bytes.' }
        $bytes = [byte[]]::new($file.Length)
        $file.ReadExactly($bytes, 0, $bytes.Length)
        if ($file.ReadByte() -ne -1) { throw 'Policy input changed.' }
        return ,$bytes
    } finally { $file.Dispose() }
}

function Get-RoleSid([JsonElement]$Object, [string]$Name) {
    $value = $Object.GetProperty($Name).GetString()
    $sid = [SecurityIdentifier]::new($value)
    if ($sid.Value -cne $value -or $value -in @('S-1-5-18','S-1-5-32-544','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464') -or
        $value -notmatch '^S-1-5-(21-|80-)') { throw "Expected a distinct non-admin user or service SID for $Name." }
    return $value
}

function Assert-EmptyBranch([RegistryKey]$Key, [string]$Child) {
    if (!$Key -or $Key.ValueCount -ne 0 -or ($Key.GetSubKeyNames() -join ',') -cne $Child) {
        throw 'Only the dedicated empty CircuitWeave/HardwareBridge/ExecutionV2 chain can be adopted.'
    }
    $security = $Key.GetAccessControl()
    if ($security.GetOwner([SecurityIdentifier]).Value -ne 'S-1-5-32-544' -or !$security.AreAccessRulesCanonical) {
        throw 'Adoption requires Administrators ownership and a canonical DACL.'
    }
    foreach ($rule in $security.GetAccessRules($true,$true,[SecurityIdentifier])) {
        if ($rule.AccessControlType -ne [AccessControlType]::Allow) { throw 'Existing deny ACL needs review.' }
        if ($rule.IdentityReference.Value -in @('S-1-5-18','S-1-5-32-544')) { continue }
        if ($rule.IdentityReference.Value -eq 'S-1-3-0' -and ($rule.PropagationFlags -band [PropagationFlags]::InheritOnly)) { continue }
        if ([int]$rule.RegistryRights -band (-bnot [int][RegistryRights]::ReadKey)) { throw 'Unexpected write ACL.' }
    }
}

function Set-PolicyAccess([RegistryKey]$Key, [string[]]$Readers, [string]$Writer) {
    # Only the container receives CreateSubKey. Its direct children inherit SetValue.
    # OWNER RIGHTS prevents a leaf owner from obtaining implicit WRITE_DAC.
    $sddl = 'O:BAD:P(A;CI;KA;;;BA)(A;CI;KA;;;SY)'
    foreach ($sid in $Readers) { $sddl += "(A;CI;KR;;;$sid)" }
    if ($Writer) {
        $sddl += "(A;;0x4;;;$Writer)(A;CIIO;0x2;;;$Writer)(A;CIIO;RC;;;OW)"
    }
    $acl = [RegistrySecurity]::new()
    $acl.SetSecurityDescriptorSddlForm($sddl, [AccessControlSections]'Owner,Access')
    $Key.SetAccessControl($acl)
}

function Open-AuthorityKey([RegistryKey]$Machine, [string]$Path, [bool]$Create) {
    if ($Create) {
        $probe = $Machine.OpenSubKey($Path)
        if ($probe) { $probe.Dispose(); throw "Key already exists: $Path" }
        $created = $Machine.CreateSubKey($Path, [RegistryKeyPermissionCheck]::ReadWriteSubTree)
        $created.Dispose()
    }
    $key = $Machine.OpenSubKey($Path, [RegistryKeyPermissionCheck]::ReadWriteSubTree, [RegistryRights]::FullControl)
    if (!$key) { throw "Cannot open $Path." }
    return $key
}

$principalData = Read-BoundedBytes $PrincipalsPath
$governanceData = Read-BoundedBytes $GovernancePath
$signerData = Read-BoundedBytes $SignersPath
& "$PSScriptRoot/Assert-ExecutionApproval.ps1" -PrincipalsBytes $principalData -GovernanceBytes $governanceData -SignersBytes $signerData -ApprovedGovernancePin $GovernanceKeySha256 -WitnessPin $CompilerWitnessKeySha256
$documents = [Collections.Generic.List[IDisposable]]::new()
try {
    foreach ($data in @($principalData,$governanceData,$signerData)) {
        $documents.Add([JsonDocument]::Parse([ReadOnlyMemory[byte]]::new($data)))
    }
    $p = $documents[0].RootElement
    $g = $documents[1].RootElement
    $s = $documents[2].RootElement
    if ($p.GetProperty('schema').GetString() -cne 'hardwarebridge/execution-principals/v2' -or
        $g.GetProperty('schema').GetString() -cne 'hardwarebridge/machine-deployment/v1' -or
        $s.GetProperty('schema').GetString() -cne 'hardwarebridge/execution-signers/v1') { throw 'Unsupported policy schema.' }
    $issuer = Get-RoleSid $p issuerSid
    $broker = Get-RoleSid $p brokerSid
    $roles = @($issuer, $broker, (Get-RoleSid $p hostSid), (Get-RoleSid $p workerSid),
        (Get-RoleSid $s controllerSid), (Get-RoleSid $s observerSid), (Get-RoleSid $s controlSourceSid), (Get-RoleSid $s witnessSourceSid))
    if (($roles | Select-Object -Unique).Count -ne 8) { throw 'Conflicting roles.' }

    $path = 'SOFTWARE\CircuitWeave\HardwareBridge\ExecutionV2'
    $machine = [RegistryKey]::OpenBaseKey([RegistryHive]::LocalMachine, [RegistryView]::Registry64)
    $documents.Add($machine)
    $paths = @('SOFTWARE\CircuitWeave','SOFTWARE\CircuitWeave\HardwareBridge',$path)
    $children = @('HardwareBridge','ExecutionV2','')
    $keys = @()
    if ($AdoptEmptyCircuitWeaveAncestors) {
        for ($i=0; $i -lt 3; $i++) {
            $key = Open-AuthorityKey $machine $paths[$i] $false
            $documents.Add($key)
            Assert-EmptyBranch $key $children[$i]
            $keys += $key
        }
    }
    if (!$PSCmdlet.ShouldProcess("HKLM64\$path", "Provision execution policy for $AttemptId")) { return }
    for ($i=0; $i -lt 3; $i++) {
        if (!$AdoptEmptyCircuitWeaveAncestors) {
            $key = Open-AuthorityKey $machine $paths[$i] $true
            $documents.Add($key)
            $keys += $key
        }
        Assert-EmptyBranch $keys[$i] $(if ($AdoptEmptyCircuitWeaveAncestors) { $children[$i] } else { '' })
        Set-PolicyAccess $keys[$i] $roles ''
    }
    $policy = $keys[2]
    foreach ($store in 'Attempts','Spent') {
        $key = Open-AuthorityKey $machine "$path\$store" $true
        $documents.Add($key)
        Assert-EmptyBranch $key ''
        $writer = if ($store -eq 'Attempts') { $issuer } else { $broker }
        Set-PolicyAccess $key $roles $writer
        $key.Flush()
    }
    $id = $AttemptId.ToString('D')
    $values = [ordered]@{
        Signers = $signerData
        GovernanceKeySha256 = [Convert]::FromHexString($GovernanceKeySha256)
        "Deployment.$id" = $governanceData
        "CompilerWitnessKeySha256.$id" = [Convert]::FromHexString($CompilerWitnessKeySha256)
        Principals = $principalData
    }
    foreach ($name in $values.Keys) {
        if ($policy.GetValueNames() -contains $name) { throw "Refusing to overwrite $name." }
        $policy.SetValue($name, $values[$name], [RegistryValueKind]::Binary)
        $policy.Flush()
    }
} finally {
    for ($i=$documents.Count-1; $i -ge 0; $i--) { $documents[$i].Dispose() }
}
