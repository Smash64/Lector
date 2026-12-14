"""Convert the Windows icon artwork to the full set of macOS ICNS sizes.

Requires Pillow. No new artwork is introduced; all sizes use LECTOR.ico.
"""
from pathlib import Path
from PIL import Image
import io
import struct

root = Path(__file__).resolve().parents[1]
source = Image.open(root / 'src/LECTOR.App/Assets/LECTOR.ico').convert('RGBA')
# Include standard and Retina representations, preserving the original 32px pixels.
chunks = []
for kind, size in [(b'icp4',16),(b'icp5',32),(b'icp6',64),(b'ic07',128),
                   (b'ic08',256),(b'ic09',512),(b'ic10',1024),(b'ic11',32),
                   (b'ic12',64),(b'ic13',256),(b'ic14',512)]:
    image = source if size == source.width else source.resize((size,size), Image.Resampling.LANCZOS)
    payload = io.BytesIO()
    image.save(payload, format='PNG')
    data = payload.getvalue()
    chunks.append(kind + struct.pack('>I',len(data)+8) + data)
body = b''.join(chunks)
(root / 'src/LECTOR.Mac/Packaging/LECTOR.icns').write_bytes(b'icns'+struct.pack('>I',len(body)+8)+body)
