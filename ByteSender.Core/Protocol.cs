using System;
using System.Collections.Generic;
using System.Text;

namespace ByteSender.Core;

public static class Protocol
{
    public const byte Version = 1;
    public const int DefaultUdpPort = 5001; //rejestrcja punching udp
    public const int DefaultTcpPort = 5002; //rejestracja punching tcp
    public const int DefaultProbePort = 5003; // port udp do wykrywania NAT
    public const string DefaultServer = "127.0.0.1"; // IP servera, miejsce spotkań
    
}

