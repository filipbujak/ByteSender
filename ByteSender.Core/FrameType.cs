using System;
using System.Collections.Generic;
using System.Text;

namespace ByteSender.Core
{
    public enum FrameType : byte
    {
        None = 0x0, //nic
        Hello = 0x1, Ack = 0x2, Ping = 0x3, Pong = 0x4, Bye = 0x5, Error = 0x6, //sterowanie
        register = 0x11, PeerInfo = 0x12, //register klient server z kodem, Peerinfo klient adres drugiej osoby
        KeyExchange = 0x21, //kryptografia
        FileOffer = 0x31, FileAccept = 0x32, FileReject = 0x33, FileChunk = 0x34, FileCancel = 0x35, FileDone = 0x36, FileResult = 0x37, //pliki
    }
}
