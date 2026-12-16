<#
.SYNOPSIS
Prints a logged-in user's ARM session: the ARMSessionId and the AxAuth bearer token AxPeg requests need.

.DESCRIPTION
Reads the app's Redis host, port and password from AppSettings.ini, then the user's entry in
the Redis hash "<app>~<db>-axloggedUser-ARM" (written by AxAuth at login: the ARMSessionId),
then the ARMTOKEN field of that session's hash. The user must be logged in through AxAuth
(Axpert web does this); both values change on every login. Prints the token: keep it private.

.EXAMPLE
.\Get-ArmSession.ps1 salmansheriff9944
.\Get-ArmSession.ps1 admin -App devpgbase114
#>
param(
    [Parameter(Mandatory = $true)][string]$User,
    [string]$App = "devpgbase114",
    [string]$Settings = (Join-Path $PSScriptRoot "..\bin\Debug\AppSettings.ini"),
    [string]$RedisCli = "C:\Program Files\Redis\redis-cli.exe"
)
$ErrorActionPreference = "Stop"

# ARM AppSettingsService.DecryptPWD: 4 digits N, N 4-digit char codes, then dtid plus 3 chars.
function Unprotect-AxPwd([string]$s) {
    if ([string]::IsNullOrEmpty($s)) { return "" }
    $n = [int]$s.Substring(0, 4)
    $rest = $s.Substring(4 + $n * 4)
    $dtid = $rest.Substring(0, $rest.Length - 3).PadRight($n, '0')
    -join (0..($n - 1) | ForEach-Object { [char]([int]$s.Substring(4 + $_ * 4, 4) - [int]$dtid[$_]) })
}

$cfg = Get-Content $Settings -Raw -Encoding UTF8 | ConvertFrom-Json
$redis = $cfg.appsettings.$App.Redis
if (-not $redis) { throw "No Redis settings for app '$App' in $Settings" }
$db = ($cfg.appconnections.$App.dbuser -split '\\')[-1]

# The installed redis-cli is an old Windows build (no REDISCLI_AUTH, no --no-auth-warning), so -a.
$cliArgs = @("-h", $redis.host, "-p", $redis.port)
$redisPwd = Unprotect-AxPwd $redis.pwd
if ($redisPwd) { $cliArgs += @("-a", $redisPwd) }
# The installed redis-cli prints nothing for --raw when piped, so read --csv ("value") and drop the quotes.
$armSessionId = (& $RedisCli @cliArgs --csv HGET "$App~$db-axloggedUser-ARM" $User | Out-String).Trim().Trim('"')
if (-not $armSessionId -or $armSessionId -eq "NIL") { throw "No ARM session for '$User' in $App. Log the user in first." }
$token = (& $RedisCli @cliArgs --csv HGET $armSessionId ARMTOKEN | Out-String).Trim().Trim('"')
if (-not $token -or $token -eq "NIL") { throw "ARM session $armSessionId has expired or holds no token. Log the user in again." }
[pscustomobject]@{ ARMSessionId = $armSessionId; armToken = $token }
