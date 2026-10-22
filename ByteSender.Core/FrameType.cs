using System;
using System.Collections.Generic;
using System.Text;

namespace ByteSender.Core
{
    public enum FrameType : byte
    {
        None = 0, // zepsute dane
        Hello = 1, // Informacje Bytesender wersja i nazwa
        FileOffer = 2, // Oferta pliku (nadawca)
        FileAccept = 3, //akceptacja pliku (odbiorca)
        FileReject = 4, //odrzucenie pliku (odbiorca)
        FileChunk = 5, //kawałek pliku
        FileCancel = 6, //Anulowanie w trakcie
        FileDone = 7, //ostatni kawałek
        FileResult = 8, // FileResult wynik sprawdzenia SHA-256 od odbiorcy (OK/BAD)”, bo obecny komentarz tylko powtarza nazwę.
        Error = 9 // Ramka z błędem

    }
}
