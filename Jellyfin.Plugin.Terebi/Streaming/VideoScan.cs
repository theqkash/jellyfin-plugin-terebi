namespace Jellyfin.Plugin.Terebi.Streaming;

/// <summary>
/// Reads an MPEG transport stream as it flows past and tells whether its video is interlaced, from the
/// stream headers alone: the H.264 sequence parameter set (frame_mbs_only_flag) or the MPEG-2 sequence
/// extension (progressive_sequence). HEVC broadcasts are progressive in practice and are reported as such.
/// Jellyfin only deinterlaces when it knows the source is interlaced; without that it hands interlaced
/// HEVC to clients, and Apple's player refuses to start it.
/// </summary>
public sealed class VideoScan
{
    private const int PacketSize = 188;
    private const int MaxScanBytes = 8 * 1024 * 1024;
    private const int MaxEsBytes = 512 * 1024;

    private readonly byte[] _carry = new byte[PacketSize];
    private int _carryLength;
    private long _scanned;
    private int _pmtPid = -1;
    private int _videoPid = -1;
    private int _videoType;
    private byte[] _es = new byte[64 * 1024];
    private int _esLength;
    private int _esScanFrom;

    /// <summary>Gets true (interlaced), false (progressive) or null (not decided yet).</summary>
    public bool? Interlaced { get; private set; }

    /// <summary>Gets whether the program carries video but no sound at all (null until the PMT was read).
    /// Off-air boards ("channel not broadcast") are typically sent that way.</summary>
    public bool? SilentVideo { get; private set; }

    /// <summary>Gets a value indicating whether more bytes can still change the answer.</summary>
    public bool Done => Interlaced is not null || _scanned >= MaxScanBytes;

    /// <summary>Feeds the next bytes of the stream; cheap once <see cref="Done"/> is true.</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        if (Done)
        {
            return;
        }

        _scanned += data.Length;
        if (_carryLength > 0)
        {
            var need = PacketSize - _carryLength;
            if (data.Length < need)
            {
                data.CopyTo(_carry.AsSpan(_carryLength));
                _carryLength += data.Length;
                return;
            }

            data[..need].CopyTo(_carry.AsSpan(_carryLength));
            data = data[need..];
            _carryLength = 0;
            if (_carry[0] == 0x47)
            {
                Packet(_carry);
            }
        }

        var i = 0;
        while (i + PacketSize <= data.Length && !Done)
        {
            if (data[i] != 0x47)
            {
                i++; // resync
                continue;
            }

            Packet(data.Slice(i, PacketSize));
            i += PacketSize;
        }

        if (!Done && i < data.Length)
        {
            // keep a partial packet for the next call; drop leading garbage that cannot start one
            var rest = data[i..];
            var sync = rest.IndexOf((byte)0x47);
            if (sync >= 0)
            {
                rest[sync..].CopyTo(_carry);
                _carryLength = rest.Length - sync;
            }
        }
    }

    private void Packet(ReadOnlySpan<byte> p)
    {
        var pusi = (p[1] & 0x40) != 0;
        var pid = ((p[1] & 0x1F) << 8) | p[2];
        var afc = (p[3] >> 4) & 3;
        if ((afc & 1) == 0)
        {
            return;
        }

        var start = 4;
        if ((afc & 2) != 0)
        {
            start += 1 + p[4];
        }

        if (start >= PacketSize)
        {
            return;
        }

        var payload = p[start..];
        if (pid == 0 && pusi)
        {
            ReadPat(payload);
        }
        else if (pid == _pmtPid && pusi && _videoPid < 0)
        {
            ReadPmt(payload);
        }
        else if (pid == _videoPid)
        {
            Video(payload, pusi);
        }
    }

    private void ReadPat(ReadOnlySpan<byte> payload)
    {
        var s = Section(payload, 0x00);
        for (var i = 8; i + 4 <= s.Length - 4; i += 4)
        {
            var program = (s[i] << 8) | s[i + 1];
            if (program != 0)
            {
                _pmtPid = ((s[i + 2] & 0x1F) << 8) | s[i + 3];
                return;
            }
        }
    }

    private void ReadPmt(ReadOnlySpan<byte> payload)
    {
        var s = Section(payload, 0x02);
        if (s.Length < 12)
        {
            return;
        }

        var video = false;
        var audio = false;
        var hevc = false;
        var i = 12 + (((s[10] & 0x0F) << 8) | s[11]);
        while (i + 5 <= s.Length - 4)
        {
            var type = s[i];
            var pid = ((s[i + 1] & 0x1F) << 8) | s[i + 2];
            var infoLength = ((s[i + 3] & 0x0F) << 8) | s[i + 4];
            switch (type)
            {
                case 0x1B: // H.264
                case 0x01: // MPEG-1 video
                case 0x02: // MPEG-2 video
                    if (!video)
                    {
                        _videoPid = pid;
                        _videoType = type;
                    }

                    video = true;
                    break;
                case 0x24: // HEVC
                    video = true;
                    hevc = true;
                    break;
                case 0x03 or 0x04 or 0x0F or 0x11 or 0x81 or 0x87:
                    audio = true;
                    break;
                case 0x06:
                    audio = true; // private data: often AC-3 or E-AC-3, so it may well be sound
                    break;
            }

            i += 5 + infoLength;
        }

        if (!video)
        {
            _pmtPid = -2; // radio or data: nothing to decide, stop looking
            Interlaced = false;
            return;
        }

        SilentVideo = !audio;
        if (hevc && _videoPid < 0)
        {
            Interlaced = false;
        }
    }

    // The section of a PSI payload (after the pointer field), cut to its declared length, or empty.
    private static ReadOnlySpan<byte> Section(ReadOnlySpan<byte> payload, byte tableId)
    {
        if (payload.Length < 1)
        {
            return default;
        }

        var at = 1 + payload[0];
        if (at + 3 > payload.Length || payload[at] != tableId)
        {
            return default;
        }

        var length = ((payload[at + 1] & 0x0F) << 8) | payload[at + 2];
        var end = Math.Min(payload.Length, at + 3 + length);
        return payload[at..end];
    }

    private void Video(ReadOnlySpan<byte> payload, bool pesStart)
    {
        if (pesStart)
        {
            // PES header: 00 00 01 id, length (2), flags (2), header data length (1), header data
            if (payload.Length < 9 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
            {
                return;
            }

            var skip = 9 + payload[8];
            if (skip >= payload.Length)
            {
                return;
            }

            payload = payload[skip..];
        }

        if (_esLength + payload.Length > _es.Length)
        {
            if (_es.Length >= MaxEsBytes)
            {
                // keep the tail, a header split across the cut is found again in the next keyframe
                var keep = Math.Min(_esLength, 64);
                _es.AsSpan(_esLength - keep, keep).CopyTo(_es);
                _esLength = keep;
                _esScanFrom = 0;
            }
            else
            {
                Array.Resize(ref _es, Math.Min(MaxEsBytes, _es.Length * 2));
            }
        }

        payload.CopyTo(_es.AsSpan(_esLength));
        _esLength += payload.Length;
        ScanEs();
    }

    private void ScanEs()
    {
        // a header is parsed once at least this many bytes follow its start code
        const int Need = 64;
        var i = Math.Max(0, _esScanFrom);
        while (i + 3 + Need <= _esLength)
        {
            if (_es[i] != 0 || _es[i + 1] != 0 || _es[i + 2] != 1)
            {
                i++;
                continue;
            }

            var body = _es.AsSpan(i + 3, Need);
            if (_videoType == 0x1B && (body[0] & 0x1F) == 7)
            {
                var r = H264Interlaced(body[1..]);
                if (r is not null)
                {
                    Interlaced = r;
                    return;
                }
            }
            else if (_videoType != 0x1B && body[0] == 0xB5 && (body[1] >> 4) == 1)
            {
                // MPEG-2 sequence extension: progressive_sequence is bit 3 of the second byte after the id
                Interlaced = ((body[2] >> 3) & 1) == 0;
                return;
            }

            i += 3;
        }

        _esScanFrom = i;
    }

    /// <summary>Reads an H.264 SPS (without the NAL header) up to frame_mbs_only_flag; null when it cannot.</summary>
    public static bool? H264Interlaced(ReadOnlySpan<byte> sps)
    {
        // drop emulation prevention bytes (00 00 03)
        Span<byte> rbsp = stackalloc byte[sps.Length];
        var n = 0;
        var zeros = 0;
        foreach (var b in sps)
        {
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }

            zeros = b == 0 ? zeros + 1 : 0;
            rbsp[n++] = b;
        }

        var r = new BitReader(rbsp[..n]);
        try
        {
            var profile = r.Bits(8);
            r.Bits(16); // constraint flags, level
            r.Ue(); // seq_parameter_set_id
            if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                var chroma = r.Ue();
                if (chroma == 3)
                {
                    r.Bits(1);
                }

                r.Ue(); // bit depth luma
                r.Ue(); // bit depth chroma
                r.Bits(1); // qpprime_y_zero_transform_bypass
                if (r.Bits(1) == 1)
                {
                    for (var i = 0; i < (chroma == 3 ? 12 : 8); i++)
                    {
                        if (r.Bits(1) == 1)
                        {
                            int last = 8, next = 8;
                            for (var j = 0; j < (i < 6 ? 16 : 64) && next != 0; j++)
                            {
                                next = (last + r.Se() + 256) % 256;
                                last = next == 0 ? last : next;
                            }
                        }
                    }
                }
            }

            r.Ue(); // log2_max_frame_num_minus4
            var pocType = r.Ue();
            if (pocType == 0)
            {
                r.Ue();
            }
            else if (pocType == 1)
            {
                r.Bits(1);
                r.Se();
                r.Se();
                var cycle = r.Ue();
                for (var i = 0; i < cycle; i++)
                {
                    r.Se();
                }
            }

            r.Ue(); // max_num_ref_frames
            r.Bits(1); // gaps_in_frame_num_value_allowed_flag
            r.Ue(); // pic_width_in_mbs_minus1
            r.Ue(); // pic_height_in_map_units_minus1
            return r.Bits(1) == 0;
        }
        catch (IndexOutOfRangeException)
        {
            return null;
        }
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _bit;

        public BitReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _bit = 0;
        }

        public int Bits(int count)
        {
            var v = 0;
            for (var i = 0; i < count; i++)
            {
                if (_bit >> 3 >= _data.Length)
                {
                    throw new IndexOutOfRangeException();
                }

                v = (v << 1) | ((_data[_bit >> 3] >> (7 - (_bit & 7))) & 1);
                _bit++;
            }

            return v;
        }

        public int Ue()
        {
            var zeros = 0;
            while (Bits(1) == 0)
            {
                if (++zeros > 31)
                {
                    throw new IndexOutOfRangeException();
                }
            }

            return zeros == 0 ? 0 : (1 << zeros) - 1 + Bits(zeros);
        }

        public int Se()
        {
            var k = Ue();
            return (k & 1) == 1 ? (k + 1) / 2 : -(k / 2);
        }
    }
}
