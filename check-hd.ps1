$c = curl.exe -s -m 8 'http://127.0.0.1:58765/channels'
$j = $c | ConvertFrom-Json
$cctv = $j | ForEach-Object { $_.channels } | Where-Object { $_.name -match '^CCTV1$|^CCTV-1$|^CCTV 1' } | Select-Object -First 1
if ($cctv) {
    Write-Output ('CCTV1 urls: ' + $cctv.urls.Count)
    $cctv.urls | Select-Object -First 6
}
Write-Output '=== channels with HD keywords ==='
$hd = @()
foreach ($g in $j) { foreach ($ch in $g.channels) { if ($ch.urls | Where-Object { $_ -match '1080|720|cztv|4k|hd' }) { $hd += $ch.name } } }
Write-Output ('HD-ish channels: ' + $hd.Count)
$hd | Select-Object -First 10
