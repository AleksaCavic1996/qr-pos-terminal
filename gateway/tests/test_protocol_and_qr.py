import base64

from qrpos_gateway import protocol
from qrpos_gateway.qr import matrix_from_text, pack, qr_fields


def test_frame_round_trip():
    msg = {"t": "st", "s": 7, "k": "paid", "l": ["450.00 RSD"]}
    assert protocol.decode(protocol.encode(msg)) == msg


def test_known_frame_bytes():
    # Pins the wire format. The device uses the same CRC-32 (ubinascii.crc32); checked on the
    # board with the standard test value crc32(b"123456789") = 0xcbf43926.
    assert protocol.encode({"t": "ping", "s": 1}) == b'@@{"t":"ping","s":1}*5c656e90\n'


def test_damaged_frame_is_rejected():
    frame = protocol.encode({"t": "ping", "s": 1})
    assert protocol.decode(frame.replace(b"ping", b"pong")) is None


def test_console_noise_is_ignored():
    for line in (b"", b">>> ", b"[MAIXPY]Pll0:freq:832000000", b"@@", b"@@{}", b"@@{}*zz", b"@@[1]*4d5cd2b6"):
        assert protocol.decode(line) is None


def test_pack_is_row_major_msb_first():
    matrix = [
        [True, False, False],
        [False, False, False],
        [False, False, True],
    ]
    n, bits = pack(matrix)
    assert n == 3
    assert bits == bytes([0b10000000, 0b10000000])


def test_qr_fields_describe_a_square_code_with_finder_patterns():
    text = "https://example.invalid/p/" + "A" * 50
    fields = qr_fields(text)
    n = fields["n"]
    bits = base64.b64decode(fields["d"])
    assert len(bits) == (n * n + 7) // 8
    matrix = matrix_from_text(text)

    def bit(x, y):
        i = y * n + x
        return bool(bits[i >> 3] & (0x80 >> (i & 7)))

    assert all(bit(x, y) == matrix[y][x] for y in range(n) for x in range(n))
    # Top-left finder pattern: dark corner, light ring, dark centre.
    assert bit(0, 0) and not bit(1, 1) and bit(3, 3)
    # A 76 character URL at error correction M needs version 5 or 6, which the 208 pixel area fits at 4 px per module.
    assert n <= 45
