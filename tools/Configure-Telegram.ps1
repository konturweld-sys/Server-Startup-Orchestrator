[CmdletBinding()]
param(
    [string]$ConfigurationPath = 'C:\ProgramData\ServerStartupOrchestrator\ServerStartupOrchestrator.ini',
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-IniValue {
    param([string[]]$Lines, [string]$Section, [string]$Key)

    $inside = $false
    foreach ($line in $Lines) {
        if ($line -match '^\s*\[([^\]]+)\]\s*$') {
            $inside = $Matches[1].Equals($Section, [StringComparison]::OrdinalIgnoreCase)
            continue
        }
        if ($inside -and $line -match ('^\s*' + [regex]::Escape($Key) + '\s*=\s*(.*)$')) {
            return $Matches[1].Trim()
        }
    }
    return $null
}

function Set-IniValue {
    param(
        [System.Collections.Generic.List[string]]$Lines,
        [string]$Section,
        [string]$Key,
        [string]$Value
    )

    $sectionStart = -1
    $sectionEnd = $Lines.Count
    for ($i = 0; $i -lt $Lines.Count; $i++) {
        if ($Lines[$i] -match '^\s*\[([^\]]+)\]\s*$') {
            if ($sectionStart -ge 0) {
                $sectionEnd = $i
                break
            }
            if ($Matches[1].Equals($Section, [StringComparison]::OrdinalIgnoreCase)) {
                $sectionStart = $i
            }
        }
    }

    if ($sectionStart -lt 0) {
        if ($Lines.Count -gt 0 -and $Lines[$Lines.Count - 1].Length -gt 0) {
            $Lines.Add('')
        }
        $Lines.Add("[$Section]")
        $Lines.Add("$Key=$Value")
        return
    }

    $keyMatchIndexes = @()
    for ($i = $sectionStart + 1; $i -lt $sectionEnd; $i++) {
        if ($Lines[$i] -match ('^\s*' + [regex]::Escape($Key) + '\s*=')) {
            $keyMatchIndexes += $i
        }
    }

    if ($keyMatchIndexes.Count -gt 1) {
        throw "INI contains duplicate [$Section] $Key entries. Resolve duplicates manually."
    }
    if ($keyMatchIndexes.Count -eq 1) {
        $Lines[$keyMatchIndexes[0]] = "$Key=$Value"
    }
    else {
        $Lines.Insert($sectionEnd, "$Key=$Value")
    }
}

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
if ($identity.User.Value -ne 'S-1-5-18') {
    throw 'This script must run as NT AUTHORITY\SYSTEM. Use an interactive LocalSystem session; do not encrypt under an administrator account.'
}

if (-not [Environment]::OSVersion.Platform.ToString().Equals('Win32NT')) {
    throw 'This script is supported only on Windows.'
}
if (-not (Test-Path -LiteralPath $ConfigurationPath -PathType Leaf)) {
    throw "INI configuration file was not found: $ConfigurationPath"
}

$service = Get-Service -Name 'ServerStartupOrchestrator' -ErrorAction SilentlyContinue
if ($null -ne $service -and $service.Status -ne 'Stopped') {
    throw 'ServerStartupOrchestrator must be fully stopped before changing Telegram credentials. This script does not stop or restart services.'
}

$ConfigurationPath = [System.IO.Path]::GetFullPath($ConfigurationPath)
$directory = [System.IO.Path]::GetDirectoryName($ConfigurationPath)
$lines = [System.Collections.Generic.List[string]]::new()
[System.IO.File]::ReadAllLines($ConfigurationPath, [System.Text.Encoding]::UTF8) | ForEach-Object { $lines.Add($_) }

$existingCiphertext = Get-IniValue -Lines $lines.ToArray() -Section 'Telegram' -Key 'EncryptedBotToken'
$hasRealCiphertext = -not [string]::IsNullOrWhiteSpace($existingCiphertext) -and
    -not $existingCiphertext.Equals('REPLACE_WITH_BASE64_DPAPI_CIPHERTEXT', [StringComparison]::OrdinalIgnoreCase)
if ($hasRealCiphertext -and -not $Force) {
    throw 'EncryptedBotToken is already configured. Re-run with -Force only when intentionally rotating the bot token.'
}

$adminChatId = (Read-Host 'Telegram AdminChatId (numeric chat ID)').Trim()
$parsedChatId = 0L
if (-not [long]::TryParse($adminChatId, [System.Globalization.NumberStyles]::Integer,
        [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsedChatId) -or $parsedChatId -eq 0) {
    throw 'AdminChatId must be a non-zero numeric Telegram chat ID.'
}

$allowedRaw = (Read-Host 'AllowedUserIds (one or more numeric user IDs, comma-separated)').Trim()
if ([string]::IsNullOrWhiteSpace($allowedRaw)) {
    throw 'AllowedUserIds must contain at least one explicit administrator user ID.'
}
$allowedIds = [System.Collections.Generic.List[string]]::new()
foreach ($item in $allowedRaw.Split(',')) {
    $value = $item.Trim()
    $parsedId = 0L
    if (-not [long]::TryParse($value, [System.Globalization.NumberStyles]::Integer,
            [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsedId) -or $parsedId -le 0) {
        throw "Invalid AllowedUserIds value: '$value'. User IDs must be positive integers."
    }
    if (-not $allowedIds.Contains($parsedId.ToString([System.Globalization.CultureInfo]::InvariantCulture))) {
        $allowedIds.Add($parsedId.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    }
}

$secureToken = Read-Host 'Telegram bot token (input is hidden)' -AsSecureString
if ($secureToken.Length -lt 30) {
    $secureToken.Dispose()
    throw 'The supplied Telegram bot token is unexpectedly short.'
}

$tokenPointer = [IntPtr]::Zero
$tokenChars = $null
$clearBytes = $null
$cipherBytes = $null
$tempPath = $null
try {
    Add-Type -AssemblyName System.Security
    $tokenPointer = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secureToken)
    $tokenChars = [char[]]::new($secureToken.Length)
    [System.Runtime.InteropServices.Marshal]::Copy($tokenPointer, $tokenChars, 0, $tokenChars.Length)

    $colonIndex = [Array]::IndexOf($tokenChars, [char]':')
    if ($colonIndex -lt 1 -or $colonIndex -ge ($tokenChars.Length - 1)) {
        throw 'The token does not have the expected Telegram bot-token structure.'
    }
    for ($i = 0; $i -lt $colonIndex; $i++) {
        if (-not [char]::IsDigit($tokenChars[$i])) {
            throw 'The token does not have the expected Telegram bot-token structure.'
        }
    }
    foreach ($character in $tokenChars) {
        if ([char]::IsWhiteSpace($character)) {
            throw 'The token must not contain whitespace.'
        }
    }

    $clearBytes = ([System.Text.UTF8Encoding]::new($false)).GetBytes($tokenChars)
    $cipherBytes = [System.Security.Cryptography.ProtectedData]::Protect(
        $clearBytes,
        $null,
        [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    $encryptedToken = [Convert]::ToBase64String($cipherBytes)

    Set-IniValue -Lines $lines -Section 'Telegram' -Key 'EncryptedBotToken' -Value $encryptedToken
    Set-IniValue -Lines $lines -Section 'Telegram' -Key 'AdminChatId' -Value $adminChatId
    Set-IniValue -Lines $lines -Section 'Telegram' -Key 'AllowedUserIds' -Value ($allowedIds -join ',')
    Set-IniValue -Lines $lines -Section 'Telegram' -Key 'Enabled' -Value 'true'
    Set-IniValue -Lines $lines -Section 'Telegram' -Key 'EnableInteractiveCommands' -Value 'true'

    $timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $backupPath = "$ConfigurationPath.before-telegram-setup-$timestamp.bak"
    $tempPath = Join-Path $directory ('.' + [System.IO.Path]::GetFileName($ConfigurationPath) + '.' + [guid]::NewGuid().ToString('N') + '.tmp')

    [System.IO.File]::WriteAllLines($tempPath, $lines.ToArray(), ([System.Text.UTF8Encoding]::new($false)))
    [System.IO.File]::Copy($ConfigurationPath, $backupPath, $false)
    [System.IO.File]::Replace($tempPath, $ConfigurationPath, $null, $true)
    $tempPath = $null

    Write-Host 'Telegram credentials were written to the server INI.' -ForegroundColor Green
    Write-Host "Backup: $backupPath"
    Write-Host 'Token was encrypted with DPAPI CurrentUser under LocalSystem. No plaintext token was written to disk.'
    Write-Host 'Telegram Enabled=true and EnableInteractiveCommands=true. Existing unrelated settings were preserved.'
}
finally {
    if ($null -ne $tokenChars) { [Array]::Clear($tokenChars, 0, $tokenChars.Length) }
    if ($null -ne $clearBytes) { [Array]::Clear($clearBytes, 0, $clearBytes.Length) }
    if ($null -ne $cipherBytes) { [Array]::Clear($cipherBytes, 0, $cipherBytes.Length) }
    if ($tokenPointer -ne [IntPtr]::Zero) {
        [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($tokenPointer)
    }
    if ($null -ne $secureToken) { $secureToken.Dispose() }
    if ($null -ne $tempPath -and [System.IO.File]::Exists($tempPath)) {
        [System.IO.File]::Delete($tempPath)
    }
}
