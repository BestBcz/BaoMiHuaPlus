param([string]$Ffmpeg = 'ffmpeg')
$ErrorActionPreference='Stop'
$dir = Join-Path $PSScriptRoot 'bin\fixtures'
New-Item -ItemType Directory -Force -Path $dir | Out-Null
Set-Content -LiteralPath (Join-Path $dir 'external.srt') -Encoding utf8 -Value "1`n00:00:00,000 --> 00:00:06,000`n字幕测试"
foreach ($codec in 'h264','hevc','av1') {
    $size = if ($codec -eq 'h264') { '640x360' } else { '3840x2160' }
    $encoder = switch ($codec) {
        'h264' { @('-c:v','libx264','-preset','ultrafast','-pix_fmt','yuv420p') }
        'hevc' { @('-c:v','libx265','-preset','ultrafast','-x265-params','pools=2:frame-threads=2:log-level=error','-pix_fmt','yuv420p10le','-color_primaries','bt2020','-color_trc','smpte2084','-colorspace','bt2020nc') }
        'av1' { @('-c:v','libaom-av1','-cpu-used','8','-row-mt','1','-tiles','2x2','-threads','4','-crf','40','-pix_fmt','yuv420p') }
    }
    & $Ffmpeg -nostdin -y -v error -f lavfi -i "smptebars=size=${size}:rate=10" -f lavfi -i 'anullsrc=r=48000:cl=stereo' -t 8 -map 0:v -map 1:a -map 1:a @encoder -g 10 -c:a aac -metadata:s:a:0 language=chi -metadata:s:a:1 language=eng (Join-Path $dir "$codec.mkv")
    if ($LASTEXITCODE -ne 0) { throw "Failed to generate $codec sample" }
    Write-Output "Created $codec"
}
& $Ffmpeg -nostdin -y -v error -i (Join-Path $dir 'h264.mkv') -map 0 -c copy -f hls -hls_time 2 -hls_list_size 0 (Join-Path $dir 'stream.m3u8')
if ($LASTEXITCODE -ne 0) { throw 'Failed to generate HLS fixture' }
