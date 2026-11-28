# Disc Image Studio on Linux (web app)

This branch adds a Linux version of
[Disc Image Studio](https://github.com/JiaFeiMiao-K-Cat/DiscImageStudio). The
Windows interface is replaced by a web page, so you can use it from any
browser on your network. The calibration, track generation and solver code is
the project's own and is unchanged. It's based on upstream commit `5fa776fe6d`
(v1.6.0 main branch).

What's added:

| Path | What it is |
|---|---|
| `tools/DiscStudioServer/` | The web app: `Program.cs` (server) and `wwwroot/index.html` (page) |
| `linux/dvdinfo.py` | Asks the drive for the disc type, blank state, DVD capacity and media ID. It needs no extra packages. |
| `linux/disc.sh` | Optional command-line helper for CDs. It uses the official CLI with default (uncalibrated) geometry. |

The app burns CDs with `wodim` and DVD-R/+R with `growisofs`. It has tabs for
the disc, the three calibration rounds (coarse, boundary and fine, with point
marking on your photos) and the picture.

## Setup on a new machine (Ubuntu/Debian)

```bash
# 1. Burners. Your user must be in the cdrom group, then log out and back in.
sudo apt install wodim growisofs python3
sudo usermod -aG cdrom "$USER"

# 2. .NET 10 SDK, installed in ~/.dotnet (no root needed)
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0

# 3. Code. The app expects this layout: ~/DiscImageStudio/{src,work,dvdinfo.py}
mkdir -p ~/DiscImageStudio && cd ~/DiscImageStudio
git clone <this-repo-url> src
cp src/linux/dvdinfo.py src/linux/disc.sh .

# 4. Build and run
~/.dotnet/dotnet build src/tools/DiscStudioServer -c Release
cd src/tools/DiscStudioServer/bin/Release/net10.0 && ~/.dotnet/dotnet DiscStudioServer.dll
```

Then open `http://<machine-ip>:5000`.

Settings, set as environment variables before starting:

| Variable | Default | Meaning |
|---|---|---|
| `DIS_URL` | `http://0.0.0.0:5000` | Address and port the app listens on |
| `DIS_WORK` | `~/DiscImageStudio/work` | Where tracks, photos and the geometry are saved |
| `DIS_DEVICE` | `/dev/sr0` | Optical drive |

Each CD track is about 810 MB and each DVD track about 4.7 GB, so keep space
free in the work folder.

**Optional, for `disc.sh` only:** put the official Linux CLI
(`DiscImageStudio-CLI-v1.6.0-linux-x64.tar.gz` from the upstream releases) in
`~/DiscImageStudio/bin/`.

## Using it

1. **Disc tab:** pick CD or DVD and press *Check again* with a blank disc in.
   For a DVD, the media ID selects a matching measured preset (e.g.
   `MCC 03RG20` = Verbatim AZO). Then *Use this disc's capacity*.
2. **Calibrate tab** (once per disc brand and drive): create a pattern, burn
   it, photograph the shiny side, upload the photo, mark the rim, the hole and
   the pattern line, press *Solve*, check the overlay, then apply. With a
   measured preset you can skip the coarse round.
3. **Picture tab:** place the image, generate the track, test burn, then burn.

A test burn runs with the laser off and writes nothing to the disc.

## Limitations compared to the Windows app

- No coarse-stage "sector scale" cross-check.
- No saving results as named presets.
- No streaming burn: each track is written to a file first, then burned.

## License

GPL-3.0-or-later, the same as upstream (see `LICENSE` and `LICENSE-NOTICE.md`).
If you share it, share the source along with it.
