<#
.SYNOPSIS
Prints a logged-in Axpert user's session id (the `s` value AxPeg requests need).

.DESCRIPTION
Reads the app's Redis host, port and password from AppSettings.ini, then reads the
user's entry in the Redis hash "<app>~<db>-axloggedUser". Its value looks like
"<user>♦<sessionid>♣limited"; this prints only the session id, never the password.
The user must be logged in to Axpert; the id changes on every login.

.EXAMPLE
.\Get-AxSessionId.ps1 salmansheriff9944
.\Get-AxSessionId.ps1 admin -App devpgbase114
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
$raw = & $RedisCli @cliArgs --csv HGET "$App~$db-axloggedUser" $User

# --csv prints ♦ and ♣ as their UTF-8 bytes \xe2\x99\xa6 and \xe2\x99\xa3.
$m = [regex]::Match("$raw", '\\xe2\\x99\\xa6(.+?)\\xe2\\x99\\xa3')
if (-not $m.Success) { throw "No Axpert session for '$User' in $App. Log the user in to Axpert first." }
$m.Groups[1].Value
