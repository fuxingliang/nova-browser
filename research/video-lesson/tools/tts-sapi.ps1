param(
    [Parameter(Mandatory = $true)][string]$Text,
    [Parameter(Mandatory = $true)][string]$Out,
    [string]$Voice = "Microsoft Yaoyao",
    [int]$Rate = -1
)

# Research-only TTS helper: Windows SAPI (offline).
# Example:
#   pwsh -File research/video-lesson/tools/tts-sapi.ps1 `
#     -Text "先记住两个靓点：2逗号2，和0.5逗号负1。" `
#     -Out research/video-lesson/lessons/zh25/assets/seg1-fix.wav

Add-Type -AssemblyName System.Speech

$dir = Split-Path -Parent $Out
if ($dir) { New-Item -ItemType Directory -Force $dir | Out-Null }

$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
try {
    $synth.SelectVoice($Voice)
    $synth.Rate = $Rate
    $synth.SetOutputToWaveFile($Out)
    $synth.Speak($Text)
}
finally {
    $synth.Dispose()
}

$file = Get-Item $Out
Write-Host ("saved: {0} ({1:N0} bytes)" -f $file.FullName, $file.Length)
