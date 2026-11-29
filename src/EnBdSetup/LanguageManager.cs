using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace EnBdSetup
{
    internal static class LanguageManager
    {
        private const uint MOVEFILE_DELAY_UNTIL_REBOOT = 0x00000004;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(
            string lpExistingFileName,
            string lpNewFileName,
            uint dwFlags);

        private static RegistryKey OpenNativeLocalMachine()
        {
            return RegistryKey.OpenBaseKey(
                RegistryHive.LocalMachine,
                Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32);
        }

        private static string GetNativeProgramFilesPath()
        {
            if (Environment.Is64BitOperatingSystem)
            {
                string pf64 = Environment.GetEnvironmentVariable("ProgramW6432");
                if (!string.IsNullOrWhiteSpace(pf64))
                    return pf64;
            }
            return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        }

        private static readonly object _logFileLock = new object();

        public static string GetSetupLogPath()
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(programData, "ekushey.org", "EnBdSetup", "setup.log");
        }

        public static void AppendSetupLogLine(string line)
        {
            try
            {
                string logPath = GetSetupLogPath();
                Directory.CreateDirectory(Path.GetDirectoryName(logPath));
                lock (_logFileLock)
                {
                    File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { }
        }

        private static string GetBackupFilePath()
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(programData, "ekushey.org", "EnBdSetup", "backup.json");
        }

        private static string GetNativePowerShellPath()
        {
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string sys = (Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess) ? "Sysnative" : "System32";
            return Path.Combine(winDir, sys, "WindowsPowerShell", "v1.0", "powershell.exe");
        }

        private static int RunPowerShellScript(string scriptContent, Action<string> log, string requiredSentinel = null)
        {
            string tempScript = Path.Combine(Path.GetTempPath(), "EnBdSetup_" + Guid.NewGuid().ToString("N") + ".ps1");
            Timer heartbeat = null;
            int sentinelSeen = 0;
            try
            {
                File.WriteAllText(tempScript, scriptContent, new UTF8Encoding(true));

                var psi = new ProcessStartInfo
                {
                    FileName = GetNativePowerShellPath(),
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + tempScript + "\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    CreateNoWindow = true
                };

                var totalSw = Stopwatch.StartNew();
                long lastActivityMs = 0;

                using (Process proc = new Process { StartInfo = psi })
                {
                    proc.OutputDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                        {
                            Interlocked.Exchange(ref lastActivityMs, totalSw.ElapsedMilliseconds);
                            if (!string.IsNullOrEmpty(requiredSentinel) &&
                                string.Equals(e.Data.Trim(), requiredSentinel, StringComparison.Ordinal))
                            {
                                Interlocked.Exchange(ref sentinelSeen, 1);
                                return;
                            }
                            log(e.Data);
                        }
                    };
                    proc.ErrorDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                        {
                            Interlocked.Exchange(ref lastActivityMs, totalSw.ElapsedMilliseconds);
                            log("[PS] " + e.Data);
                        }
                    };
                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    heartbeat = new Timer(_ =>
                    {
                        long elapsed = totalSw.ElapsedMilliseconds;
                        long idle = elapsed - Interlocked.Read(ref lastActivityMs);
                        if (idle >= 14000)
                        {
                            TimeSpan ts = TimeSpan.FromMilliseconds(elapsed);
                            log(string.Format("Still working... ({0}m {1:00}s elapsed)", (int)ts.TotalMinutes, ts.Seconds));
                        }
                    }, null, 15000, 15000);

                    proc.WaitForExit();
                    if (proc.ExitCode == 0 && !string.IsNullOrEmpty(requiredSentinel) && Volatile.Read(ref sentinelSeen) == 0)
                    {
                        return 99;
                    }
                    return proc.ExitCode;
                }
            }
            finally
            {
                if (heartbeat != null)
                {
                    try { heartbeat.Dispose(); } catch { }
                }
                try { if (File.Exists(tempScript)) File.Delete(tempScript); } catch { }
            }
        }

        public static void EnsureEnGbLanguagePack(Action<string> log)
        {
            string ps = @"
$ErrorActionPreference = 'Continue'
$ProgressPreference    = 'SilentlyContinue'

function Get-EnGbPackStatus {
    try {
        if (Get-Command Get-InstalledLanguage -ErrorAction SilentlyContinue) {
            # Materialize full array without truncating the pipeline, avoiding
            # PipelineStoppedException in LanguagePackManagement on Windows 11.
            $langs = @(Get-InstalledLanguage)
            foreach ($item in $langs) {
                if ($item -and ($item.LanguageId -ieq 'en-GB')) {
                    return [string]$item.LanguagePacks
                }
            }
            return 'Absent'
        }
    } catch { }
    if (Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Control\MUI\UILanguages\en-GB') {
        return 'RegistryMUI'
    }
    return 'Absent'
}

$cv = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue
$isSingleLang = ($cv -and (($cv.EditionID -match 'SingleLanguage') -or ($cv.ProductName -match 'Single Language')))

if ($isSingleLang) {
    Write-Output 'Windows Single Language edition detected; skipping display language pack download.'
    Write-Output '[ENBD_PREREQ_OK]'
    exit 0
}

$packStatus = Get-EnGbPackStatus
Write-Output ('Checking English (United Kingdom) [en-GB] language pack status: ' + $packStatus)
if ($packStatus -match 'LpCab|LXP|RegistryMUI') {
    Write-Output ('English (United Kingdom) [en-GB] language pack is already installed (' + $packStatus + ').')
    Write-Output '[ENBD_PREREQ_OK]'
    exit 0
}

if (Get-Command Install-Language -ErrorAction SilentlyContinue) {
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        if ($attempt -eq 1) {
            Write-Output 'Downloading English (United Kingdom) [en-GB] language pack for en-GB input & spellcheck...'
        } else {
            Write-Output 'Retrying English (United Kingdom) [en-GB] language pack download in 10 seconds...'
            Start-Sleep -Seconds 10
        }
        try {
            Install-Language -Language 'en-GB' -ExcludeFeatures -ErrorAction Stop | Out-Null
        } catch {
            Write-Output ('Install-Language attempt ' + $attempt + ' error: ' + $_.Exception.Message)
        }
        $packStatus = Get-EnGbPackStatus
        Write-Output ('Post-attempt ' + $attempt + ' en-GB language pack status: ' + $packStatus)
        if ($packStatus -match 'LpCab|LXP|RegistryMUI') {
            Write-Output ('Installed English (United Kingdom) [en-GB] language pack (' + $packStatus + ').')
            if (Get-Command Add-WindowsCapability -ErrorAction SilentlyContinue) {
                Write-Output 'Adding lightweight en-GB basic typing / spellcheck capability...'
                try {
                    Add-WindowsCapability -Online -Name 'Language.Basic~~~en-GB~0.0.1.0' -ErrorAction Stop | Out-Null
                } catch {
                    Write-Output ('Note: Basic typing capability skipped (' + $_.Exception.Message + ').')
                }
            }
            Write-Output '[ENBD_PREREQ_OK]'
            exit 0
        }
    }
    Write-Output 'ERROR: Could not download English (United Kingdom) [en-GB] language pack.'
    exit 2
}

if (Get-Command Add-WindowsCapability -ErrorAction SilentlyContinue) {
    Write-Output 'Downloading en-GB basic typing / spellcheck capability...'
    $basicOk = $false
    try {
        Add-WindowsCapability -Online -Name 'Language.Basic~~~en-GB~0.0.1.0' -ErrorAction Stop | Out-Null
        $basicOk = $true
    } catch {
        Write-Output ('Capability Language.Basic~~~en-GB~0.0.1.0 download error: ' + $_.Exception.Message)
    }
    if (-not $basicOk) {
        Write-Output 'ERROR: Could not download required en-GB language capabilities.'
        exit 2
    }
    Write-Output '[ENBD_PREREQ_OK]'
    exit 0
}

Write-Output 'Note: Neither Install-Language nor Add-WindowsCapability is available on this OS build.'
Write-Output '[ENBD_PREREQ_OK]'
exit 0
";
            int exitCode = RunPowerShellScript(ps, log, "[ENBD_PREREQ_OK]");
            if (exitCode == 2)
            {
                throw new InvalidOperationException(
                    "Could not download the English (United Kingdom) [en-GB] language pack required for English input and spellchecking. " +
                    "Please verify your internet connection and Windows Update service, then run the installer again. " +
                    "No system settings were changed.");
            }
            if (exitCode == 99)
            {
                throw new InvalidOperationException("Language pack prerequisite script stopped unexpectedly before completing.");
            }
            if (exitCode != 0)
            {
                throw new InvalidOperationException("Language pack prerequisite check exited with code " + exitCode + ".");
            }
        }

        public static void ConfigureLanguagesAndDisplay(string klid, Action<string> log)
        {
            string backupPath = GetBackupFilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath));

            string ps = @"
$ErrorActionPreference = 'Continue'
$ProgressPreference    = 'SilentlyContinue'
$backupPath = '" + backupPath.Replace("'", "''") + @"'
$klidLower  = '" + klid.ToLowerInvariant() + @"'
$klidUpper  = '" + klid.ToUpperInvariant() + @"'

$preloadPath    = 'HKCU:\Keyboard Layout\Preload'
$substPath      = 'HKCU:\Keyboard Layout\Substitutes'
$intlPath       = 'HKCU:\Control Panel\International'
$geoPath        = 'HKCU:\Control Panel\International\Geo'
$defPreloadPath = 'Registry::HKEY_USERS\.DEFAULT\Keyboard Layout\Preload'
$defSubstPath   = 'Registry::HKEY_USERS\.DEFAULT\Keyboard Layout\Substitutes'
$defIntlPath    = 'Registry::HKEY_USERS\.DEFAULT\Control Panel\International'
$defGeoPath     = 'Registry::HKEY_USERS\.DEFAULT\Control Panel\International\Geo'
$userProfRoot   = 'HKCU:\Control Panel\International\User Profile'
$userProfBak    = 'HKCU:\Control Panel\International\User Profile System Backup'

if (-not (Test-Path $preloadPath)) { New-Item -Path $preloadPath -Force | Out-Null }
if (-not (Test-Path $substPath))   { New-Item -Path $substPath -Force | Out-Null }

function Get-CultureOptOutState {
    try {
        if (Get-Command Get-WinCultureFromLanguageListOptOut -ErrorAction SilentlyContinue) {
            return [bool](Get-WinCultureFromLanguageListOptOut)
        }
    } catch { }
    $p = Get-ItemProperty -Path $userProfRoot -Name 'HttpAcceptLanguageOptOut' -ErrorAction SilentlyContinue
    return ($p -and ([int]$p.HttpAcceptLanguageOptOut -ne 0))
}

function Set-CultureOptOutState([bool]$optOut) {
    if (Get-Command Set-WinCultureFromLanguageListOptOut -ErrorAction SilentlyContinue) {
        try {
            Set-WinCultureFromLanguageListOptOut -OptOut $optOut -ErrorAction Stop
            return
        } catch { }
    }
    if (-not (Test-Path $userProfRoot)) { New-Item -Path $userProfRoot -Force | Out-Null }
    New-ItemProperty -Path $userProfRoot -Name 'HttpAcceptLanguageOptOut' -Value ($(if ($optOut) { 1 } else { 0 })) -PropertyType DWord -Force | Out-Null
}

function Snapshot-IntlValues([string]$regDrivePath) {
    $snap = [ordered]@{}
    if (-not (Test-Path $regDrivePath)) { return $snap }
    $props = Get-ItemProperty -Path $regDrivePath -ErrorAction SilentlyContinue
    if (-not $props) { return $snap }
    foreach ($p in $props.PSObject.Properties) {
        if ($p.Name -notlike 'PS*') {
            $snap[$p.Name] = [string]$p.Value
        }
    }
    return $snap
}

# 1. Back up current international, display language & keyboard settings once before first install
$existingList = @()
try { $existingList = @(Get-WinUserLanguageList) } catch { }

if (-not (Test-Path $backupPath)) {
    try {
        $origCulture = (Get-Culture).Name
        $origGeo     = (Get-WinHomeLocation).GeoId
        $origOptOut  = Get-CultureOptOutState
        $origSysUi   = ''
        try {
            if (Get-Command Get-SystemPreferredUILanguage -ErrorAction SilentlyContinue) {
                $origSysUi = [string](Get-SystemPreferredUILanguage)
            }
        } catch { }
        $origUiOver  = ''
        try {
            $uObj = Get-WinUILanguageOverride
            if ($uObj) { $origUiOver = [string]$uObj.Name }
        } catch { }
        $origPrefUi  = ''
        try {
            $dObj = Get-ItemProperty -Path 'HKCU:\Control Panel\Desktop' -Name 'PreferredUILanguages' -ErrorAction SilentlyContinue
            if ($dObj -and $dObj.PreferredUILanguages) {
                $origPrefUi = [string](@($dObj.PreferredUILanguages)[0])
            }
        } catch { }

        $preloadObj  = Get-ItemProperty -Path $preloadPath -ErrorAction SilentlyContinue
        $origPreload = [ordered]@{}
        if ($preloadObj) {
            foreach ($prop in $preloadObj.PSObject.Properties) {
                if ($prop.Name -match '^[0-9]+$') {
                    $origPreload[$prop.Name] = [string]$prop.Value
                }
            }
        }
        $substObj  = Get-ItemProperty -Path $substPath -ErrorAction SilentlyContinue
        $origSubst = [ordered]@{}
        if ($substObj) {
            foreach ($prop in $substObj.PSObject.Properties) {
                if ($prop.Name -notlike 'PS*') {
                    $origSubst[$prop.Name] = [string]$prop.Value
                }
            }
        }
        $origList = @()
        foreach ($lang in $existingList) {
            $origList += [PSCustomObject]@{
                LanguageTag = $lang.LanguageTag
                Tips        = @($lang.InputMethodTips)
            }
        }
        $backup = [PSCustomObject]@{
            Culture       = $origCulture
            GeoId         = $origGeo
            CultureOptOut = $origOptOut
            SystemUiLang  = $origSysUi
            UiOverride    = $origUiOver
            PreferredUi   = $origPrefUi
            Languages     = $origList
            Preload       = $origPreload
            Subst         = $origSubst
            DefIntl       = (Snapshot-IntlValues $defIntlPath)
        }
        $backup | ConvertTo-Json -Depth 6 | Set-Content -Path $backupPath -Encoding UTF8
        Write-Output 'Backed up previous language, region, and keyboard settings.'
    } catch {
        Write-Output ('Warning: Could not save backup: ' + $_.Exception.Message)
    }
}

# 2. Check English (United Kingdom) [en-GB] language pack availability for en-GB input & spellcheck
function Get-EnGbPackStatus {
    try {
        if (Get-Command Get-InstalledLanguage -ErrorAction SilentlyContinue) {
            $langs = @(Get-InstalledLanguage)
            foreach ($item in $langs) {
                if ($item -and ($item.LanguageId -ieq 'en-GB')) {
                    return [string]$item.LanguagePacks
                }
            }
            return 'Absent'
        }
    } catch { }
    if (Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Control\MUI\UILanguages\en-GB') {
        return 'RegistryMUI'
    }
    return 'Absent'
}

$cv = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue
$isSingleLang = ($cv -and (($cv.EditionID -match 'SingleLanguage') -or ($cv.ProductName -match 'Single Language')))
$hasEnGb = $false

if ($isSingleLang) {
    Write-Output 'Windows Single Language edition detected; keeping built-in display language untouched.'
} else {
    $packStatus = Get-EnGbPackStatus
    $hasEnGb = ($packStatus -match 'LpCab|LXP|RegistryMUI')
    if (-not $hasEnGb -and (Get-Command Install-Language -ErrorAction SilentlyContinue)) {
        Write-Output 'ERROR: en-GB language pack is missing.'
        exit 2
    }
}

function Set-EnGbDisplayLanguage {
    if ($isSingleLang -or (-not $hasEnGb)) { return }

    if (Get-Command Set-SystemPreferredUILanguage -ErrorAction SilentlyContinue) {
        try {
            Set-SystemPreferredUILanguage -Language 'en-GB' -ErrorAction Stop
        } catch {
            Write-Output ('Note setting system UI language to en-GB: ' + $_.Exception.Message)
        }
    }

    try {
        Set-WinUILanguageOverride -Language 'en-GB'
    } catch {
        Write-Output ('Note setting user UI language override to en-GB: ' + $_.Exception.Message)
    }

    try {
        New-ItemProperty -Path 'HKCU:\Control Panel\Desktop' -Name 'PreferredUILanguagesPending' -Value ([string[]]@('en-GB')) -PropertyType MultiString -Force | Out-Null
    } catch {
        Write-Output ('Note writing PreferredUILanguagesPending: ' + $_.Exception.Message)
    }
}

# 3. Clear any stale default input method override and stale substitutes (including V1.0.1e a0xx0409)
try { Set-WinDefaultInputMethodOverride } catch { }
$staleSubst = Get-ItemProperty -Path $substPath -ErrorAction SilentlyContinue
if ($staleSubst) {
    foreach ($p in $staleSubst.PSObject.Properties) {
        if ($p.Name -notlike 'PS*') {
            $vStr = [string]$p.Value
            if ($vStr -match '^a0[0-9a-fA-F]{2}(0409|0809)$' -or $p.Name -ieq '00000409' -or $p.Name -ieq 'd0000409' -or $p.Name -ieq '00000809' -or $p.Name -ieq 'd0000809' -or $p.Name -ieq '00004009') {
                Remove-ItemProperty -Path $substPath -Name $p.Name -ErrorAction SilentlyContinue
            }
        }
    }
}

# 4. Set en-GB (0809) as the single English input language with US with Taka sign (<0809>:<KLID>)
#    so applications recognise British English for spellchecking while keeping all non-English
#    languages (such as bn-BD) and stripping en-US / en-IN / legacy en-BD typing entries.
$targetTip = '0809:' + $klidUpper
$substSlot = 'd0000809'

try {
    $enGbList = New-WinUserLanguageList -Language 'en-GB'
    $enGbLang = $enGbList[0]
    $enGbLang.InputMethodTips.Clear()
    $enGbLang.InputMethodTips.Add($targetTip)

    $newLangList = New-Object 'System.Collections.Generic.List[Microsoft.InternationalSettings.Commands.WinUserLanguage]'
    $newLangList.Add($enGbLang)
    foreach ($lang in $existingList) {
        if ($lang.LanguageTag -notlike 'en*') {
            $newLangList.Add($lang)
        }
    }
    Set-WinUserLanguageList -LanguageList $newLangList -Force
    Write-Output ('Configured en-GB input language with tip ' + $targetTip + ' (US with Taka sign).')
} catch {
    Write-Output ('Note: User language list not updated (e.g. Server Core): ' + $_.Exception.Message)
}

# 5. Purge phantom US (00000409) / UK (00000809) / legacy en-BD transient entries from HKCU Preload & User Profile
$preloadObj  = Get-ItemProperty -Path $preloadPath -ErrorAction SilentlyContinue
$keptPreload = New-Object 'System.Collections.Generic.List[string]'

if ($preloadObj) {
    $orderedProps = $preloadObj.PSObject.Properties |
        Where-Object { $_.Name -match '^[0-9]+$' } |
        Sort-Object { [int]$_.Name }

    foreach ($p in $orderedProps) {
        $val = ([string]$p.Value).Trim().ToLowerInvariant()
        if ([string]::IsNullOrWhiteSpace($val)) { continue }

        # Drop standard US/UK base/subst slots and any custom a0xx0409/a0xx0809 slots (re-added cleanly at slot 1)
        if ($val -in @('00000409', 'd0000409', '00000809', 'd0000809', '00004009', $substSlot, $klidLower)) { continue }
        if ($val -match '^a0[0-9a-f]{2}(0409|0809)$') { continue }

        if (-not $keptPreload.Contains($val)) {
            $keptPreload.Add($val)
        }
    }
}

if ($preloadObj) {
    foreach ($p in $preloadObj.PSObject.Properties) {
        if ($p.Name -match '^[0-9]+$') {
            Remove-ItemProperty -Path $preloadPath -Name $p.Name -ErrorAction SilentlyContinue
        }
    }
}
Set-ItemProperty -Path $preloadPath -Name '1' -Value $substSlot
$idx = 2
foreach ($otherVal in $keptPreload) {
    Set-ItemProperty -Path $preloadPath -Name ([string]$idx) -Value $otherVal
    $idx++
}
Set-ItemProperty -Path $substPath -Name $substSlot -Value $klidLower

# Clean stale en-US and en-BD subkeys from User Profile so ghost entries never return
foreach ($rootKey in @($userProfRoot, $userProfBak)) {
    foreach ($staleLang in @('en-US', 'en-BD')) {
        $stalePath = Join-Path $rootKey $staleLang
        if (Test-Path $stalePath) {
            Remove-Item -Path $stalePath -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

try {
    Set-WinDefaultInputMethodOverride -InputTip $targetTip
} catch { }

Write-Output ('Cleaned Preload (' + $substSlot + ' -> ' + $klidLower + ') and set default keyboard to ' + $targetTip + '.')

# 6. Opt out of language-list culture override and activate en-BD Regional Format + Bangladesh GeoId (23)
Set-CultureOptOutState -optOut $true
Set-Culture -CultureInfo 'en-BD'
Set-WinHomeLocation -GeoId 23
Write-Output 'Activated en-BD Regional Format (12-hr AM/PM, DD/MM/YYYY, Taka, Lakh/Crore) with culture opt-out enabled.'

# Helper to write en-BD regional format (12-hour AM/PM time, DD/MM/YYYY, Taka, Lakh/Crore, A4, Metric)
# and en-GB + US with Taka sign keyboard into any loaded user hive root (e.g. Registry::HKEY_USERS\.DEFAULT or HKLM\TempDefUser)
function Apply-EnBdHiveSettings([string]$hiveRoot) {
    $hIntl    = Join-Path $hiveRoot 'Control Panel\International'
    $hGeo     = Join-Path $hiveRoot 'Control Panel\International\Geo'
    $hPreload = Join-Path $hiveRoot 'Keyboard Layout\Preload'
    $hSubst   = Join-Path $hiveRoot 'Keyboard Layout\Substitutes'
    $hProfEn  = Join-Path $hiveRoot 'Control Panel\International\User Profile\en-GB'

    if (-not (Test-Path $hIntl))    { New-Item -Path $hIntl    -Force | Out-Null }
    if (-not (Test-Path $hGeo))     { New-Item -Path $hGeo     -Force | Out-Null }
    if (-not (Test-Path $hPreload)) { New-Item -Path $hPreload -Force | Out-Null }
    if (-not (Test-Path $hSubst))   { New-Item -Path $hSubst   -Force | Out-Null }
    if (-not (Test-Path $hProfEn))  { New-Item -Path $hProfEn  -Force | Out-Null }

    # Regional locale & 12-hour AM/PM clock + DD/MM/YYYY + Taka + Lakh/Crore + A4 + Metric
    Set-ItemProperty -Path $hIntl -Name 'Locale'           -Value '00000809'        -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'LocaleName'       -Value 'en-BD'           -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sCountry'         -Value 'Bangladesh'      -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iCountry'         -Value '880'             -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sCurrency'        -Value ([char]0x09F3)  -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iCurrDigits'      -Value '2'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iCurrency'        -Value '0'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iNegCurr'         -Value '1'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sDecimal'         -Value '.'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sThousand'        -Value ','               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sGrouping'        -Value '3;2;0'           -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sMonDecimalSep'   -Value '.'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sMonThousandSep'  -Value ','               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sMonGrouping'     -Value '3;2;0'           -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sNativeDigits'    -Value '0123456789'      -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'NumShape'         -Value '1'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sDate'            -Value '/'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sShortDate'       -Value 'dd/MM/yyyy'      -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sLongDate'        -Value 'dddd, d MMMM yyyy' -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sTime'            -Value ':'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sShortTime'       -Value 'h:mm tt'         -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'sTimeFormat'      -Value 'h:mm:ss tt'      -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iTime'            -Value '0'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iTimePrefix'      -Value '0'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iTLZero'          -Value '0'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 's1159'            -Value 'AM'              -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 's2359'            -Value 'PM'              -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iFirstDayOfWeek'  -Value '6'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iMeasure'         -Value '0'               -Force | Out-Null
    Set-ItemProperty -Path $hIntl -Name 'iPaperSize'       -Value '9'               -Force | Out-Null

    Set-ItemProperty -Path $hGeo  -Name 'Nation'           -Value '23'              -Force | Out-Null

    # Keyboard layout (US with Taka sign on slot 1)
    $pObj = Get-ItemProperty -Path $hPreload -ErrorAction SilentlyContinue
    if ($pObj) {
        foreach ($prop in $pObj.PSObject.Properties) {
            if ($prop.Name -match '^[0-9]+$') {
                Remove-ItemProperty -Path $hPreload -Name $prop.Name -ErrorAction SilentlyContinue
            }
        }
    }
    Set-ItemProperty -Path $hPreload -Name '1' -Value $substSlot -Force | Out-Null

    $sObj = Get-ItemProperty -Path $hSubst -ErrorAction SilentlyContinue
    if ($sObj) {
        foreach ($prop in $sObj.PSObject.Properties) {
            if ($prop.Name -notlike 'PS*') {
                $vStr = [string]$prop.Value
                if ($vStr -match '^a0[0-9a-fA-F]{2}(0409|0809)$' -or $prop.Name -ieq '00000409' -or $prop.Name -ieq 'd0000409' -or $prop.Name -ieq '00000809' -or $prop.Name -ieq 'd0000809' -or $prop.Name -ieq '00004009') {
                    Remove-ItemProperty -Path $hSubst -Name $prop.Name -ErrorAction SilentlyContinue
                }
            }
        }
    }
    Set-ItemProperty -Path $hSubst -Name $substSlot -Value $klidLower -Force | Out-Null

    # User Profile tip under en-GB
    $enProps = Get-ItemProperty -Path $hProfEn -ErrorAction SilentlyContinue
    if ($enProps) {
        foreach ($prop in $enProps.PSObject.Properties) {
            if ($prop.Name -like '0809:*') {
                Remove-ItemProperty -Path $hProfEn -Name $prop.Name -ErrorAction SilentlyContinue
            }
        }
    }
    New-ItemProperty -Path $hProfEn -Name $targetTip -Value 1 -PropertyType DWord -Force | Out-Null

    foreach ($staleLang in @('en-US', 'en-BD')) {
        $stalePath = Join-Path (Join-Path $hiveRoot 'Control Panel\International\User Profile') $staleLang
        if (Test-Path $stalePath) {
            Remove-Item -Path $stalePath -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

# 7. Sync settings to Welcome screen & New user accounts across Windows 10, LTSC & Windows 11
if (Get-Command Copy-UserInternationalSettingsToSystem -ErrorAction SilentlyContinue) {
    try {
        Copy-UserInternationalSettingsToSystem -WelcomeScreen $true -NewUser $true -ErrorAction Stop
        Write-Output 'Copied international settings to Welcome screen and New User template.'
    } catch {
        Write-Output ('Note from Copy-UserInternationalSettingsToSystem: ' + $_.Exception.Message)
    }
}

# Explicitly enforce 12-hr AM/PM en-BD format & US with Taka sign on .DEFAULT (Welcome / Lock screen)
try {
    Apply-EnBdHiveSettings 'Registry::HKEY_USERS\.DEFAULT'
    Write-Output 'Applied 12-hr AM/PM en-BD regional settings and US with Taka sign to Welcome screen (.DEFAULT).'
} catch {
    Write-Output ('Note updating .DEFAULT hive: ' + $_.Exception.Message)
}

# Also apply to C:\Users\Default\NTUSER.DAT so newly created user accounts inherit it automatically
$defaultNtUser = Join-Path $env:SystemDrive 'Users\Default\NTUSER.DAT'
if (Test-Path $defaultNtUser) {
    $tempMount = 'HKLM\EnBdTempDefaultHive'
    $loaded = $false
    try {
        & reg.exe load $tempMount $defaultNtUser >$null 2>&1
        if ($LASTEXITCODE -eq 0) {
            $loaded = $true
            Apply-EnBdHiveSettings ('Registry::' + $tempMount)
            Write-Output 'Applied 12-hr AM/PM en-BD regional settings and US with Taka sign to Default User profile (NTUSER.DAT).'
        } else {
            Write-Output 'Note: Could not mount C:\Users\Default\NTUSER.DAT directly (may already be in use).'
        }
    } catch {
        Write-Output ('Note updating NTUSER.DAT: ' + $_.Exception.Message)
    } finally {
        if ($loaded) {
            [gc]::Collect()
            [gc]::WaitForPendingFinalizers()
            Start-Sleep -Milliseconds 200
            & reg.exe unload $tempMount >$null 2>&1 | Out-Null
        }
    }
}

# 8. Activate en-GB display language LAST so user language list / system copy cannot overwrite it
Set-EnGbDisplayLanguage
Write-Output '[ENBD_CONFIG_OK]'
";

            int exitCode = RunPowerShellScript(ps, log, "[ENBD_CONFIG_OK]");
            if (exitCode == 99)
                throw new InvalidOperationException("Language configuration script stopped unexpectedly before completing.");
            if (exitCode != 0)
                throw new InvalidOperationException("Language configuration exited with code " + exitCode + ".");
        }

        public static void RestorePreviousLanguages(Action<string> log)
        {
            string backupPath = GetBackupFilePath();
            string ps = @"
$ErrorActionPreference = 'Continue'
$ProgressPreference    = 'SilentlyContinue'
$backupPath     = '" + backupPath.Replace("'", "''") + @"'
$preloadPath    = 'HKCU:\Keyboard Layout\Preload'
$substPath      = 'HKCU:\Keyboard Layout\Substitutes'
$defPreloadPath = 'Registry::HKEY_USERS\.DEFAULT\Keyboard Layout\Preload'
$defSubstPath   = 'Registry::HKEY_USERS\.DEFAULT\Keyboard Layout\Substitutes'
$defIntlPath    = 'Registry::HKEY_USERS\.DEFAULT\Control Panel\International'
$userProfRoot   = 'HKCU:\Control Panel\International\User Profile'
$userProfBak    = 'HKCU:\Control Panel\International\User Profile System Backup'
$userProfEnBd   = Join-Path $userProfRoot 'en-BD'
$userProfBackup = Join-Path $userProfBak  'en-BD'

function Remove-EnBdSubstitutes([string]$path) {
    if (Test-Path $path) {
        $obj = Get-ItemProperty -Path $path -ErrorAction SilentlyContinue
        if ($obj) {
            foreach ($p in $obj.PSObject.Properties) {
                if ($p.Name -notlike 'PS*') {
                    $vStr = [string]$p.Value
                    if ($vStr -match '^a0[0-9a-fA-F]{2}(0409|0809)$' -or $p.Name -ieq '00000409' -or $p.Name -ieq 'd0000409' -or $p.Name -ieq '00000809' -or $p.Name -ieq 'd0000809' -or $p.Name -ieq '00004009') {
                        Remove-ItemProperty -Path $path -Name $p.Name -ErrorAction SilentlyContinue
                    }
                }
            }
        }
    }
}

function Restore-HiveIntl([string]$hIntl, $snapObj) {
    if (-not $snapObj) { return }
    if (-not (Test-Path $hIntl)) { New-Item -Path $hIntl -Force | Out-Null }
    foreach ($p in $snapObj.PSObject.Properties) {
        if ($p.Name -notlike 'PS*') {
            Set-ItemProperty -Path $hIntl -Name $p.Name -Value ([string]$p.Value) -Force -ErrorAction SilentlyContinue
        }
    }
}

if (Test-Path $backupPath) {
    try {
        $b = Get-Content -Path $backupPath -Raw -Encoding UTF8 | ConvertFrom-Json

        if ($null -ne $b.CultureOptOut) {
            if (Get-Command Set-WinCultureFromLanguageListOptOut -ErrorAction SilentlyContinue) {
                try { Set-WinCultureFromLanguageListOptOut -OptOut ([bool]$b.CultureOptOut) } catch { }
            }
        }

        if ($b.Culture -and ($b.Culture -ine 'en-BD')) {
            Set-Culture -CultureInfo $b.Culture
        } else {
            Set-Culture -CultureInfo 'en-US'
        }
        if ($b.GeoId) {
            Set-WinHomeLocation -GeoId ([int]$b.GeoId)
        }

        try { Set-WinDefaultInputMethodOverride } catch { }

        $restored = New-Object 'System.Collections.Generic.List[Microsoft.InternationalSettings.Commands.WinUserLanguage]'
        foreach ($item in $b.Languages) {
            if ($item.LanguageTag -ieq 'en-BD') { continue }
            $tmp = New-WinUserLanguageList -Language $item.LanguageTag
            if ($tmp -and $tmp.Count -gt 0) {
                $lang = $tmp[0]
                if ($item.Tips -and $item.Tips.Count -gt 0) {
                    $lang.InputMethodTips.Clear()
                    foreach ($t in $item.Tips) {
                        if ([string]$t -notmatch ':A0[0-9A-Fa-f]{2}(0409|0809)$') {
                            $lang.InputMethodTips.Add([string]$t)
                        }
                    }
                    if ($lang.InputMethodTips.Count -eq 0 -and $item.LanguageTag -like 'en*') {
                        $lang.InputMethodTips.Add('0409:00000409')
                    }
                }
                $restored.Add($lang)
            }
        }
        if ($restored.Count -eq 0) {
            $restored = New-WinUserLanguageList -Language 'en-US'
        }
        try { Set-WinUserLanguageList -LanguageList $restored -Force } catch { }

        Remove-EnBdSubstitutes $substPath
        Remove-EnBdSubstitutes $defSubstPath
        if (Test-Path $substPath) {
            if ($b.Subst) {
                foreach ($p in $b.Subst.PSObject.Properties) {
                    if ($p.Name -notlike 'PS*' -and (([string]$p.Value) -notmatch '^a0[0-9a-fA-F]{2}(0409|0809)$')) {
                        Set-ItemProperty -Path $substPath -Name $p.Name -Value ([string]$p.Value)
                    }
                }
            }
        }

        if (Test-Path $preloadPath) {
            if ($b.Preload) {
                $validPreload = @()
                foreach ($p in $b.Preload.PSObject.Properties) {
                    if ($p.Name -match '^[0-9]+$' -and (([string]$p.Value) -notmatch '^a0[0-9a-fA-F]{2}(0409|0809)$')) {
                        $validPreload += $p
                    }
                }
                if ($validPreload.Count -gt 0) {
                    Get-ItemProperty -Path $preloadPath -ErrorAction SilentlyContinue |
                        ForEach-Object {
                            foreach ($p in $_.PSObject.Properties) {
                                if ($p.Name -match '^[0-9]+$') {
                                    Remove-ItemProperty -Path $preloadPath -Name $p.Name -ErrorAction SilentlyContinue
                                }
                            }
                        }
                    foreach ($p in $validPreload) {
                        Set-ItemProperty -Path $preloadPath -Name $p.Name -Value ([string]$p.Value)
                    }
                }
            }
        }

        Remove-Item -Path $userProfEnBd   -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -Path $userProfBackup -Recurse -Force -ErrorAction SilentlyContinue

        if ($b.DefIntl) {
            Restore-HiveIntl $defIntlPath $b.DefIntl
        }

        $defaultNtUser = Join-Path $env:SystemDrive 'Users\Default\NTUSER.DAT'
        if ($b.DefIntl -and (Test-Path $defaultNtUser)) {
            $tempMount = 'HKLM\EnBdTempDefaultRestore'
            $loaded = $false
            try {
                & reg.exe load $tempMount $defaultNtUser >$null 2>&1
                if ($LASTEXITCODE -eq 0) {
                    $loaded = $true
                    Restore-HiveIntl ('Registry::' + $tempMount + '\Control Panel\International') $b.DefIntl
                }
            } catch { } finally {
                if ($loaded) {
                    [gc]::Collect()
                    [gc]::WaitForPendingFinalizers()
                    Start-Sleep -Milliseconds 200
                    & reg.exe unload $tempMount >$null 2>&1 | Out-Null
                }
            }
        }

        if ($b.SystemUiLang -and (Get-Command Set-SystemPreferredUILanguage -ErrorAction SilentlyContinue)) {
            try { Set-SystemPreferredUILanguage -Language ([string]$b.SystemUiLang) } catch { }
        }
        if ($b.UiOverride) {
            try { Set-WinUILanguageOverride -Language ([string]$b.UiOverride) } catch { }
        } else {
            try { Set-WinUILanguageOverride } catch { }
        }
        $restoreUi = ''
        if ($b.PreferredUi) { $restoreUi = [string]$b.PreferredUi }
        elseif ($b.SystemUiLang) { $restoreUi = [string]$b.SystemUiLang }
        if ($restoreUi) {
            try {
                New-ItemProperty -Path 'HKCU:\Control Panel\Desktop' -Name 'PreferredUILanguagesPending' -Value ([string[]]@($restoreUi)) -PropertyType MultiString -Force | Out-Null
            } catch { }
        }

        Remove-Item -Path $backupPath -Force -ErrorAction SilentlyContinue
        Write-Output 'Restored previous Windows language, region, and keyboard settings.'
    } catch {
        Write-Output ('Warning restoring backup: ' + $_.Exception.Message)
    }
} else {
    Write-Output 'No backup found; resetting regional format cleanly to en-US.'
    try {
        Set-Culture -CultureInfo 'en-US'
        try { Set-WinUILanguageOverride } catch { }
        try { Set-WinDefaultInputMethodOverride } catch { }
        Remove-EnBdSubstitutes $substPath
        Remove-EnBdSubstitutes $defSubstPath
        $fallback = New-WinUserLanguageList -Language 'en-US'
        Set-WinUserLanguageList -LanguageList $fallback -Force
        Remove-Item -Path $userProfEnBd   -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -Path $userProfBackup -Recurse -Force -ErrorAction SilentlyContinue
        if (Get-Command Copy-UserInternationalSettingsToSystem -ErrorAction SilentlyContinue) {
            try { Copy-UserInternationalSettingsToSystem -WelcomeScreen $true -NewUser $true } catch { }
        } elseif (Test-Path $defPreloadPath) {
            Set-ItemProperty -Path $defPreloadPath -Name '1' -Value '00000409'
        }
        if (Get-Command Set-SystemPreferredUILanguage -ErrorAction SilentlyContinue) {
            try { Set-SystemPreferredUILanguage -Language 'en-US' } catch { }
        }
        try {
            New-ItemProperty -Path 'HKCU:\Control Panel\Desktop' -Name 'PreferredUILanguagesPending' -Value ([string[]]@('en-US')) -PropertyType MultiString -Force | Out-Null
        } catch { }
    } catch { }
}
";
            RunPowerShellScript(ps, log);
        }

        public static void RegisterUninstaller(Action<string> log)
        {
            string progFiles = GetNativeProgramFilesPath();
            string setupDir = Path.Combine(progFiles, "ekushey.org", "EnBdSetup");
            Directory.CreateDirectory(setupDir);

            string installedExe = Path.Combine(setupDir, "en-BD-Setup.exe");
            string currentExe = Process.GetCurrentProcess().MainModule.FileName;
            if (!string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(installedExe), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(currentExe, installedExe, true);
            }

            string regPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + Constants.UninstallKeyName;
            using (RegistryKey hklm = OpenNativeLocalMachine())
            using (RegistryKey key = hklm.CreateSubKey(regPath))
            {
                if (key != null)
                {
                    key.SetValue("DisplayName", Constants.ProductDisplayName);
                    key.SetValue("Publisher", Constants.Publisher);
                    key.SetValue("DisplayVersion", Constants.ProductVersion);
                    key.SetValue("DisplayIcon", installedExe);
                    key.SetValue("InstallLocation", setupDir);
                    key.SetValue("UninstallString", "\"" + installedExe + "\" /uninstall-ui");
                    key.SetValue("QuietUninstallString", "\"" + installedExe + "\" /uninstall");
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }
            }
            log("Registered uninstaller in Windows Installed Apps.");
        }

        public static void UnregisterUninstaller(Action<string> log)
        {
            string regPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + Constants.UninstallKeyName;
            try
            {
                using (RegistryKey hklm = OpenNativeLocalMachine())
                {
                    hklm.DeleteSubKeyTree(regPath, false);
                }
                log("Removed entry from Installed Apps.");
                string progFiles = GetNativeProgramFilesPath();
                string setupDir = Path.Combine(progFiles, "ekushey.org", "EnBdSetup");
                string installedExe = Path.Combine(setupDir, "en-BD-Setup.exe");
                if (File.Exists(installedExe)) { MoveFileEx(installedExe, null, MOVEFILE_DELAY_UNTIL_REBOOT); }
                if (Directory.Exists(setupDir)) { MoveFileEx(setupDir, null, MOVEFILE_DELAY_UNTIL_REBOOT); }
            }
            catch (Exception ex)
            {
                log("Note removing uninstall key: " + ex.Message);
            }
        }
    }
}
```[cite: 3, 5]