namespace MultiSerialTool.Protocols.Serial;

/// <summary>
/// Modbus RTU 帧辅助：追加 CRC16（低字节在前）与按功能码推算应答帧长度。
/// </summary>
public static class ModbusRtu
{
    /// <summary>按归一化 HEX 追加 CRC16，返回整帧 HEX；空帧原样返回</summary>
    public static string AppendCrc(string normalizedHex)
    {
        var body = Crc16.HexToBytes(normalizedHex);
        if (body.Length == 0)
            return normalizedHex;

        ushort crc = Crc16.Compute(body);
        string crcHex = $"{crc & 0xFF:X2} {(crc >> 8) & 0xFF:X2}";
        return $"{normalizedHex} {crcHex}";
    }

    /// <summary>校验整帧 CRC16（低字节在前），长度不足或校验不符返回 false</summary>
    public static bool IsValidCrc(byte[] frame)
    {
        if (frame.Length < 4)
            return false;

        ushort expected = Crc16.Compute(frame.AsSpan(0, frame.Length - 2).ToArray());
        return frame[^2] == (expected & 0xFF) && frame[^1] == ((expected >> 8) & 0xFF);
    }

    /// <summary>
    /// 按功能码推算一条 RTU 应答帧的整帧长度。
    /// 首部字节不足或功能码未知时返回 false，由调用方交给空闲兜底。
    /// </summary>
    public static bool TryGetFrameLength(IReadOnlyList<byte> buffer, int offset, int count, out int frameLength)
    {
        frameLength = 0;
        if (count < 2)
            return false;

        byte func = buffer[offset + 1];

        // 异常应答：地址 + (功能码|0x80) + 异常码 + CRC16
        if ((func & 0x80) != 0)
        {
            frameLength = 5;
            return true;
        }

        switch (func)
        {
            // 读请求类应答：地址 + 功能码 + 字节数 + 数据 + CRC16
            case 0x01:
            case 0x02:
            case 0x03:
            case 0x04:
            case 0x17:
                if (count < 3)
                    return false;
                byte byteCount = buffer[offset + 2];
                if (byteCount > 250)
                    return false;
                frameLength = 5 + byteCount;
                return true;

            // 写单个/多个线圈或寄存器应答：回显前 6 字节 + CRC16
            case 0x05:
            case 0x06:
            case 0x0F:
            case 0x10:
                frameLength = 8;
                return true;

            default:
                return false;
        }
    }
}
