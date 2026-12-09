# Rewrites a .glb whose textures use MSFT_texture_dds so each texture points at a PNG decoded
# from its DDS (Pillow), for Blender's importer, which ignores the extension.
#   py glb_dds_to_png.py <in.glb> <out.glb>
import io
import json
import struct
import sys

from PIL import Image


def main() -> None:
    data = open(sys.argv[1], "rb").read()
    magic, version, _ = struct.unpack_from("<III", data, 0)
    offset = 12
    json_len, _ = struct.unpack_from("<II", data, offset)
    gltf = json.loads(data[offset + 8: offset + 8 + json_len])
    offset += 8 + json_len
    bin_len, _ = struct.unpack_from("<II", data, offset)
    blob = bytearray(data[offset + 8: offset + 8 + bin_len])

    def view_bytes(index: int) -> bytes:
        view = gltf["bufferViews"][index]
        start = view.get("byteOffset", 0)
        return bytes(blob[start: start + view["byteLength"]])

    converted: dict[int, int] = {}
    for texture in gltf.get("textures", []):
        dds = texture.get("extensions", {}).get("MSFT_texture_dds")
        if not dds:
            continue
        source = dds["source"]
        if source not in converted:
            image = gltf["images"][source]
            picture = Image.open(io.BytesIO(view_bytes(image["bufferView"])))
            picture.load()
            png = io.BytesIO()
            picture.convert("RGBA").save(png, "PNG")
            while len(blob) % 4:
                blob.append(0)
            gltf["bufferViews"].append({"buffer": 0, "byteOffset": len(blob), "byteLength": len(png.getvalue())})
            blob.extend(png.getvalue())
            gltf["images"].append({"bufferView": len(gltf["bufferViews"]) - 1, "mimeType": "image/png"})
            converted[source] = len(gltf["images"]) - 1
        texture["source"] = converted[source]
        del texture["extensions"]["MSFT_texture_dds"]
    for key in ("extensionsUsed", "extensionsRequired"):
        if key in gltf:
            gltf[key] = [e for e in gltf[key] if e != "MSFT_texture_dds"]
    gltf["buffers"][0]["byteLength"] = len(blob)

    text = json.dumps(gltf).encode("utf-8")
    text += b" " * (-len(text) % 4)
    while len(blob) % 4:
        blob.append(0)
    out = struct.pack("<III", magic, version, 12 + 8 + len(text) + 8 + len(blob))
    out += struct.pack("<II", len(text), 0x4E4F534A) + text + struct.pack("<II", len(blob), 0x004E4942) + bytes(blob)
    open(sys.argv[2], "wb").write(out)


if __name__ == "__main__":
    main()
