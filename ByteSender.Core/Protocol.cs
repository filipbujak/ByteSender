using System;
using System.Collections.Generic;
using System.Text;

namespace ByteSender.Core;

public static class Protocol
{
    public const byte Version = 1;
    public const int DefaultUdpPort = 47001; //rejestrcja punching udp
    public const int DefaultTcpPort = 47002; //rejestracja punching tcp
    public const int DefaultProbePort = 47003; // port udp do wykrywania NAT
    public const string DefaultServer = "127.0.0.1"; // IP servera, miejsce spotkań
    public const ushort Signature = 0x4253;  // "BS" – znak rozpoznawczy ByteSendera
    public const int HeaderSize = 13;    // długość nagłówka w bajtach

    public const int MaxPayloadSize = 1 << 20;
}

