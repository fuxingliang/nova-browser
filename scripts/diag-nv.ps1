# 验证 Nova 主进程不再加载 D3D/NVIDIA 模块（NVIDIA 覆盖层检测的触发源）
$p = Get-Process Nova -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Host 'Nova not running'; exit 1 }
$m = $p.Modules | Where-Object { $_.FileName -match 'd3d|nvidia|_nv|nvoglv|NvOA|GameStream' } | ForEach-Object { $_.FileName }
if ($m) { Write-Host 'FOUND:'; $m } else { Write-Host 'no d3d/nvidia modules in Nova.exe' }
