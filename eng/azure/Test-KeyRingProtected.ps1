# Verifies that the Data Protection key ring of the run's task database is wrapped with Azure Key Vault
# (CLD-042).
#
#   powershell -File eng/azure/Test-KeyRingProtected.ps1 [-Connection <ADO.NET string>]    # exit 0 = protected
#
# Reads every row of mcp_server.data_protection_keys (columns name, xml; the table of the sample server, created
# by `migrate`) with the admin connection of the run (MCPTASKS_SQLSERVER_CONNECTION, set by New-RunDatabase.ps1),
# and checks the stored XML with Test-KeyRingXml. The XML is never printed.
#
# What a protected ring looks like (read from the package Azure.Extensions.AspNetCore.DataProtection.Keys 1.6.5
# and the Data Protection framework; the check passes on the ring of a hosting developer environment):
#   - ProtectKeysWithAzureKeyVault installs AzureKeyVaultXmlEncryptor. Its output is an element `encryptedKey`
#     (with the comment "This key is encrypted with Azure Key Vault.") and the decryptor type
#     `Azure.Extensions.AspNetCore.DataProtection.Keys.AzureKeyVaultXmlDecryptor` (the pre-2.0 name
#     `Microsoft.AspNetCore.DataProtection.AzureKeyVault.AzureKeyVaultXmlDecryptor` is also accepted).
#   - The framework replaces the secret element (`masterKey`, marked requiresEncryption="true") with
#     `<encryptedSecret decryptorType="..."> ... </encryptedSecret>`. An unprotected ring keeps `masterKey`
#     with its warning comment "the key below is in an unencrypted form".
#   - A `revocation` row holds no secret and is skipped.

[CmdletBinding()]
param([string]$Connection = $env:MCPTASKS_SQLSERVER_CONNECTION, [int]$MinKeys = 1)

$ErrorActionPreference = 'Stop'

# Pure. Takes the XML texts of the key ring rows. Returns { Protected; KeyCount; Problems }.
function Test-KeyRingXml {
    param([string[]]$Xml, [int]$MinKeys = 1)
    $problems = @()
    $keys = 0
    $row = 0
    foreach ($text in @($Xml)) {
        $row++
        $doc = New-Object System.Xml.XmlDocument
        try { $doc.LoadXml($text) }
        catch { $problems += "row ${row}: not parsable XML"; continue }
        $root = $doc.DocumentElement.LocalName
        if ($root -eq 'revocation') { continue }
        if ($root -ne 'key') { $problems += "row ${row}: unexpected root element '$root'"; continue }
        $keys++
        $all = @($doc.SelectNodes('//*'))
        if ($all | Where-Object { $_.LocalName -eq 'masterKey' }) {
            $problems += "row ${row}: holds a plain masterKey element (not wrapped)"
        }
        foreach ($el in $all) {
            foreach ($a in @($el.Attributes)) {
                if ($a.LocalName -eq 'requiresEncryption' -and $a.Value -eq 'true') {
                    $problems += "row ${row}: element '$($el.LocalName)' still has requiresEncryption=true (not wrapped)"
                }
            }
        }
        if ($doc.OuterXml -match 'unencrypted form') { $problems += "row ${row}: carries the unencrypted-key warning" }
        $secrets = @($all | Where-Object { $_.LocalName -eq 'encryptedSecret' })
        $viaVault = @($secrets | Where-Object { $_.GetAttribute('decryptorType') -match 'AzureKeyVaultXmlDecryptor' })
        if ($viaVault.Count -eq 0) { $problems += "row ${row}: no encryptedSecret with the Azure Key Vault decryptor type" }
        elseif ($secrets.Count -ne $viaVault.Count) { $problems += "row ${row}: an encryptedSecret uses another decryptor type" }
        if (-not ($all | Where-Object { $_.LocalName -eq 'encryptedKey' })) { $problems += "row ${row}: no encryptedKey element" }
    }
    if ($keys -lt $MinKeys) { $problems += "found $keys key row(s), expected at least $MinKeys" }
    return [pscustomobject]@{ Protected = ($problems.Count -eq 0); KeyCount = $keys; Problems = $problems }
}

function Read-KeyRingXml([string]$Connection) {
    $type = $null
    foreach ($t in 'Microsoft.Data.SqlClient.SqlConnection', 'System.Data.SqlClient.SqlConnection') {
        try { $c = New-Object $t; $c.Dispose(); $type = $t; break } catch { }
    }
    if (-not $type) { throw 'No SQL client type is available in this PowerShell (Microsoft.Data.SqlClient or System.Data.SqlClient).' }
    $conn = New-Object $type -ArgumentList $Connection
    $rows = @()
    try {
        $conn.Open()
        $cmd = $conn.CreateCommand()
        $cmd.CommandText = 'SELECT xml FROM mcp_server.data_protection_keys ORDER BY id'
        $reader = $cmd.ExecuteReader()
        while ($reader.Read()) { $rows += [string]$reader.GetValue(0) }
        $reader.Dispose()
    }
    finally { $conn.Dispose() }
    return $rows
}

if ($MyInvocation.InvocationName -ne '.') {
    if (-not $Connection) { throw 'MCPTASKS_SQLSERVER_CONNECTION is not set and no -Connection was given.' }
    $rows = Read-KeyRingXml $Connection
    $verdict = Test-KeyRingXml -Xml $rows -MinKeys $MinKeys
    if ($verdict.Protected) {
        Write-Host "Key ring protected: $($verdict.KeyCount) key row(s), every one wrapped with Azure Key Vault."
        exit 0
    }
    Write-Host '::error::The Data Protection key ring is NOT protected with Azure Key Vault:'
    $verdict.Problems | ForEach-Object { Write-Host "  $_" }
    exit 1
}
