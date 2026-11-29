"""One-off generator for src/WorldEngine.Core/Trees/koppen-geiger-0p1.bin (ticket #68).

Source: Beck, H. E., T. R. McVicar, N. Vergopolan, A. Berg, N. J. Lutsko, A. Dufour, Z. Zeng,
X. Jiang, A. I. J. M. van Dijk and D. G. Miralles. High-resolution (1 km) Koppen-Geiger maps for
1901-2099 based on constrained CMIP6 projections. Scientific Data 10, 724 (2023).
Data: https://doi.org/10.6084/m9.figshare.21789074 (koppen_geiger_tif.zip), licence CC BY 4.0.

The script reads only 1991_2020/koppen_geiger_0p1.tif (about 0.2 MB) out of the 130 MB zip with
HTTP range requests, and writes the same grid unchanged (3600 x 1800 cells of 0.1 degree, row 0
at 90 N, column 0 at 180 W, values 0 = sea/no data and 1-30 as in the dataset's legend.txt) as
gzip-compressed run-length rows:

    "WEKG", uint16 width, uint16 height, then per row: uint16 run count, then per run
    uint8 code, uint16 length (all little-endian).

Needs Python 3 with numpy and Pillow. Usage:
    python tools/koppen/make_koppen_grid.py src/WorldEngine.Core/Trees/koppen-geiger-0p1.bin
"""
import gzip
import io
import struct
import sys
import urllib.request
import zipfile

import numpy as np
from PIL import Image

ZIP_URL = "https://ndownloader.figshare.com/files/61012822"
MEMBER = "1991_2020/koppen_geiger_0p1.tif"


class HttpFile(io.RawIOBase):
    """A read-only seekable file over HTTP range requests."""

    def __init__(self, url):
        with urllib.request.urlopen(urllib.request.Request(url, method="HEAD")) as r:
            self.url = r.geturl()
            self.size = int(r.headers["Content-Length"])
        self.pos = 0

    def seekable(self):
        return True

    def readable(self):
        return True

    def tell(self):
        return self.pos

    def seek(self, offset, whence=0):
        self.pos = offset if whence == 0 else self.pos + offset if whence == 1 else self.size + offset
        return self.pos

    def readinto(self, buffer):
        n = min(len(buffer), self.size - self.pos)
        if n <= 0:
            return 0
        request = urllib.request.Request(self.url, headers={"Range": "bytes=%d-%d" % (self.pos, self.pos + n - 1)})
        with urllib.request.urlopen(request) as r:
            data = r.read()
        buffer[:len(data)] = data
        self.pos += len(data)
        return len(data)


def main(out_path):
    archive = zipfile.ZipFile(io.BufferedReader(HttpFile(ZIP_URL), 1 << 16))
    grid = np.array(Image.open(io.BytesIO(archive.read(MEMBER))))
    height, width = grid.shape
    assert (width, height) == (3600, 1800), grid.shape
    assert grid.max() <= 30
    body = bytearray(b"WEKG" + struct.pack("<HH", width, height))
    for row in grid:
        runs = []
        start = 0
        for c in range(1, width + 1):
            if c == width or row[c] != row[start]:
                runs.append((int(row[start]), c - start))
                start = c
        body += struct.pack("<H", len(runs))
        for code, length in runs:
            body += struct.pack("<BH", code, length)
    with open(out_path, "wb") as f:
        f.write(gzip.compress(bytes(body), 9, mtime=0))
    print("wrote", out_path)


if __name__ == "__main__":
    main(sys.argv[1])
