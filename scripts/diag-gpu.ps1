# Nova.exe 是否还有 GPU 活动（NVIDIA 游戏候选检测的依据）
$pid_ = (Get-Process Nova | Select-Object -First 1).Id
$c = Get-Counter '\GPU Engine(*)\Utilization Percentage' -ErrorAction SilentlyContinue
$hits = $c.CounterSamples | Where-Object { $_.Path -match "pid_$pid_" -and $_.CookedValue -gt 0 }
if ($hits) { Write-Host 'GPU ACTIVE:'; $hits | ForEach-Object { "$($_.Path) = $($_.CookedValue)" } }
else { Write-Host "no GPU activity for Nova pid $pid_" }
