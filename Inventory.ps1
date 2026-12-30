[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$ErrorActionPreference = 'Stop'
function Item($group,$name,$current,$maker,$key,$icon,$installDir) {
    if ($name) {
        [pscustomobject]@{Group=$group;Name=[string]$name;Current=[string]$current
            Maker=[string]$maker;Key=[string]$key;Icon=[string]$icon;InstallDir=[string]$installDir}
    }
}
function Read-Part($name,[scriptblock]$query) {
    try { & $query } catch { Item 'Warning' $name $_.Exception.Message }
}
$items = @(
    Read-Part Registry {
        foreach ($path in 'HKLM:\SOFTWARE\Microsoft','HKLM:\SOFTWARE\WOW6432Node\Microsoft','HKCU:\Software\Microsoft') {
            Get-ItemProperty "$path\Windows\CurrentVersion\Uninstall\*" -ErrorAction SilentlyContinue |
                Where-Object { $_.DisplayName -and !$_.SystemComponent } | ForEach-Object {
                    Item Applications $_.DisplayName $_.DisplayVersion $_.Publisher $_.PSChildName $_.DisplayIcon $_.InstallLocation
                }
        }
    }
    Read-Part Store {
        Get-AppxPackage -PackageTypeFilter Main | Where-Object { !$_.IsFramework } | ForEach-Object {
            Item Applications $_.Name $_.Version $_.PublisherId $_.PackageFamilyName
        }
    }
    Read-Part Clients {
        Get-StartApps | Where-Object Name -Match '^(Adobe Creative Cloud|Steam|Epic Games Launcher|Ubisoft Connect|Uplay|Ubisoft Game Launcher|Origin|Battle\.net|Blizzard Battle\.net|EA app|EA Desktop|EA|Xbox|GOG GALAXY|GOG GALAXY 2\.0|Riot Client|Rockstar Games Launcher|Amazon Games|Amazon Games App|itch|itch\.io|Playnite|Humble App|Bethesda\.net Launcher|Wargaming\.net Game Center|2K Launcher|Microsoft Store|Autodesk Access)$' | ForEach-Object {
            Item Client $_.Name '' '' $_.AppID
        }
    }
    Read-Part Windows {
        $os=Get-CimInstance Win32_OperatingSystem
        $v=Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
        Item Windows $os.Caption "$($os.Version).$($v.UBR)" "Microsoft  $($v.DisplayVersion)" OS
    }
    Read-Part Patches {
        Get-HotFix | ForEach-Object { Item Windows $_.HotFixID $_.HotFixID $_.Description }
    }
    Read-Part Drivers {
        Get-CimInstance Win32_PnPSignedDriver | ForEach-Object {
            Item Drivers $_.DeviceName $_.DriverVersion $_.DriverProviderName $_.HardwareID
        }
    }
    Read-Part Hardware {
        Get-CimInstance Win32_ComputerSystem | ForEach-Object { Item Hardware $_.Model '' $_.Manufacturer PC }
        Get-CimInstance Win32_BaseBoard | ForEach-Object { Item Hardware $_.Product $_.Version $_.Manufacturer Board }
        Get-CimInstance Win32_BIOS | ForEach-Object { Item Hardware BIOS $_.SMBIOSBIOSVersion $_.Manufacturer BIOS }
        Get-CimInstance Win32_Processor | ForEach-Object { Item Hardware $_.Name $_.Revision $_.Manufacturer CPU }
        Get-CimInstance Win32_VideoController | ForEach-Object { Item Hardware $_.Name $_.DriverVersion $_.AdapterCompatibility GPU }
        Get-CimInstance Win32_PhysicalMemory | ForEach-Object { Item Hardware "$(([string]$_.PartNumber).Trim())  $($_.Capacity/1GB) GB" "$($_.ConfiguredClockSpeed) MT/s" $_.Manufacturer $_.DeviceLocator }
        Get-CimInstance Win32_DiskDrive | ForEach-Object { Item Hardware $_.Model $_.FirmwareRevision $_.InterfaceType $_.DeviceID }
        Get-CimInstance Win32_NetworkAdapter -Filter 'PhysicalAdapter=True' | ForEach-Object { Item Hardware $_.Name '' $_.Manufacturer $_.PNPDeviceID }
    }
)
ConvertTo-Json -InputObject $items -Compress
