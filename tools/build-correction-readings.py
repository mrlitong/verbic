"""Derive the embedded readings from Unicode 17.0 Unihan.zip (stdlib only).

Download https://www.unicode.org/Public/17.0.0/ucd/Unihan.zip outside the repo,
then run: python tools/build-correction-readings.py /path/to/Unihan.zip
Source and license: THIRD_PARTY_NOTICES.md, licenses/Unicode.txt.
"""
import collections
import gzip
import hashlib
from pathlib import Path
import sys
import unicodedata
import zipfile

source = Path(sys.argv[1]).read_bytes()
if hashlib.sha256(source).hexdigest() != 'f7a48b2b545acfaa77b2d607ae28747404ce02baefee16396c5d2d7a8ef34b5e':
    raise SystemExit('Expected the pinned Unicode 17.0 Unihan.zip')
with zipfile.ZipFile(sys.argv[1]) as archive:
    lines = archive.read('Unihan_Readings.txt').decode('utf-8').splitlines()
readings = collections.defaultdict(set)
for line in lines:
    if not line or line.startswith('#'):
        continue
    code, field, value = line.split('\t')
    if field not in ('kMandarin', 'kHanyuPinyin', 'kXHC1983', 'kTGHZ2013'):
        continue
    for group in value.split():
        for syllable in group.split(':')[-1].split(','):
            # Remove tone marks but distinguish ü from u. All readings, not just the first.
            syllable = unicodedata.normalize('NFD', syllable).replace('u\u0308', 'v')
            syllable = ''.join(c for c in syllable if not unicodedata.combining(c))
            readings[chr(int(code[2:], 16))].add(syllable)
groups = collections.defaultdict(list)
for char, sounds in sorted(readings.items()):
    groups[','.join(sorted(sounds))].append(char)
body = ''.join(sounds + '\t' + ''.join(chars) + '\n' for sounds, chars in sorted(groups.items())).encode('utf-8')
output = Path(__file__).resolve().parents[1] / 'desktop/Verbic.Core/Data/CorrectionReadings.txt.gz'
output.parent.mkdir(exist_ok=True)
# Fixed header and timestamp make regeneration byte-for-byte reproducible.
with output.open('wb') as stream:
    with gzip.GzipFile(filename='', mode='wb', fileobj=stream, mtime=0) as compressed:
        compressed.write(body)
print(f'{len(readings)} characters; {len(body)} -> {output.stat().st_size} bytes')
