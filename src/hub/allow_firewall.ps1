# Lets the trackers reach this PC: opens the tracker ports for devices in the same local network, and removes inbound
# "block" rules of the Python that runs the service (Windows creates them when its question is answered with "Cancel").
# Started by UTK-Hub.exe after the user clicks the button; Windows asks for administrator rights.
param([string]$Python = "", [switch]$WhatIf)
$ErrorActionPreference = "Stop"
try {
    if ($Python -and (Test-Path -LiteralPath $Python)) {
        Get-NetFirewallApplicationFilter -Program $Python -ErrorAction SilentlyContinue | Get-NetFirewallRule |
            Where-Object { $_.Direction -eq "Inbound" -and $_.Action -eq "Block" } | Remove-NetFirewallRule -WhatIf:$WhatIf
    }
    $rules = @(
        @{ DisplayName = "UTK Hub TCP"; Protocol = "TCP"; LocalPort = @(9005, 3680, 8053, 8054, 15680) },
        @{ DisplayName = "UTK Hub UDP"; Protocol = "UDP"; LocalPort = @(9005) }
    )
    foreach ($r in $rules) {
        if (-not (Get-NetFirewallRule -DisplayName $r.DisplayName -ErrorAction SilentlyContinue)) {
            New-NetFirewallRule @r -Direction Inbound -Action Allow -Profile Any -RemoteAddress LocalSubnet -WhatIf:$WhatIf | Out-Null
        }
    }
    exit 0
} catch {
    exit 1
}
