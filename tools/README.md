# bench.sh

Codec shootout for the recorder. Encodes one reference clip many ways and scores each with
VMAF, so configs can be compared at equal *quality* rather than at equal settings.

## Make a reference

Must be lossless, and must contain representative motion. A static desktop compresses to
almost nothing and tells you nothing.

```
ffmpeg -f lavfi -i "ddagrab=output_idx=0:framerate=60:video_size=1920x1080:offset_x=0:offset_y=0" \
  -t 30 -vf "hwdownload,format=bgra,format=yuv420p,setparams=colorspace=bt709:range=pc" \
  -c:v libx264 -preset ultrafast -qp 0 D:/ref.mkv
```

## Run

```
bash tools/bench.sh D:/ref.mkv D:/benchout
```

Writes `results.tsv`. Read it by finding, for a target VMAF, which row has the smallest file.

## Gotchas already handled

- `log_path` for libvmaf must be RELATIVE. A Windows drive colon is parsed as ffmpeg's
  filter-option separator and you silently get no log and no score.
- `-nostdin` is required or ffmpeg blocks reading stdin inside a script. The recorder itself
  must NOT use it: graceful stop writes `q` to stdin.
- Encode fps is unreliable on short clips because AMF init overhead (~1s) dominates. Use a
  reference of 20s or more before trusting the fps column.
