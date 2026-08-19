Start-Sleep -Seconds 75
Write-Output '=== probe log (count) ==='
$log = "$env:LOCALAPPDATA\Nova\tvserver.log"
$probe = (Get-Content $log -ErrorAction SilentlyContinue | Select-String 'probe').Count
Write-Output ('probe entries: ' + $probe)
Get-Content $log -Tail 4 -ErrorAction SilentlyContinue
Write-Output '=== CCTV1 urls after probe ==='
$c = curl.exe -s -m 8 'http://127.0.0.1:58765/channels'
$j = $c | ConvertFrom-Json
$cctv = $j | ForEach-Object { $_.channels } | Where-Object { $_.name -match '^CCTV1$|^CCTV-1$|^CCTV 1' } | Select-Object -First 1
if ($cctv) {
    Write-Output ('Name: ' + $cctv.name + ' | urls: ' + $cctv.urls.Count)
    $cctv.urls | Select-Object -First 6
}
