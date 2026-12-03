# Read Windows' own notification history independently of the sender's return value.
param([Parameter(Mandatory)][string]$Payload, [string]$FixtureConfig)
$ErrorActionPreference = 'Stop'
$Payload = [IO.Path]::GetFullPath($Payload)
if ($FixtureConfig) {
  $config = [IO.Path]::GetFullPath($FixtureConfig)
  if ([IO.Path]::GetFileName([IO.Path]::GetDirectoryName($config)) -notlike 'orchestra-close-*') { throw 'Expected an isolated desktop fixture.' }
} else {
  $work = Join-Path ([IO.Path]::GetTempPath()) ('orchestra-toast-test-' + [Guid]::NewGuid().ToString('N'))
  [void][IO.Directory]::CreateDirectory($work)
  $config = Join-Path $work 'orchestra.json'
  [IO.File]::WriteAllText($config,'{}')
}
$sha = [Security.Cryptography.SHA256]::Create()
try { $id = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($config.ToUpperInvariant()))).Replace('-','').Substring(0,16).ToLowerInvariant() } finally { $sha.Dispose() }
$app = 'Orchestra.Inbox.' + $id; $scheme = 'orchestra-inbox-' + $id
Add-Type -Path (Join-Path $Payload 'desktop/windows/WinRT.Runtime.dll')
Add-Type -Path (Join-Path $Payload 'desktop/windows/Microsoft.Windows.SDK.NET.dll')
$history = [Windows.UI.Notifications.ToastNotificationManager]::History
try {
  if (!$FixtureConfig) {
    & dotnet (Join-Path $Payload 'desktop/windows/Orchestra.Desktop.Windows.dll') --inbox-notification $config test
    if ($LASTEXITCODE -ne 0) { throw ('Native notifier returned 0x{0:X8} (2 = disabled by Windows).' -f [int]$LASTEXITCODE) }
  }
  $until = [DateTime]::UtcNow.AddSeconds(6)
  do { $matches = @($history.GetHistory($app) | Where-Object { $_.Content.GetXml().Contains('Orchestra test notification') }); if ($matches.Count) { break }; Start-Sleep -Milliseconds 100 } while ([DateTime]::UtcNow -lt $until)
  if (!$matches.Count) { throw 'The test alert did not reach Windows Notification Center.' }
  $toast = [xml]$matches[0].Content.GetXml()
  if ($toast.toast.activationType -ne 'protocol' -or $toast.toast.launch -ne "${scheme}:review") { throw 'Toast is missing its review-only activation.' }
  $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey("Software\Classes\$scheme\shell\open\command")
  try { $command = $key.GetValue(''); if (!$command.EndsWith((' __review-inbox "'+$config+'"')) -or $command.Contains('%1')) { throw 'The OS activation is not bound to the fixture profile.' } } finally { $key.Dispose() }
  'Windows Notification Center retained the redacted test toast with the expected review action.'
} finally {
  try { $history.Clear($app) } catch { }
  foreach ($sub in @("Software\Classes\AppUserModelId\$app","Software\Classes\$scheme")) { [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($sub,$false) }
  if (!$FixtureConfig) { [IO.Directory]::Delete($work,$true) }
}
