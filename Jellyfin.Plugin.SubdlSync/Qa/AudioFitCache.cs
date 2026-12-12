// This file is part of Sub Scribe (https://github.com/nrg80/sub-scribe)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Sub Scribe is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or (at
// your option) any later version.
//
// Sub Scribe is distributed WITHOUT ANY WARRANTY; without even the implied
// warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.SubScribe.Qa;

/// <summary>
/// F-M912: the envelope the audio fit reads, in its OWN database — three days, 128 MB ceiling.
/// </summary>
/// <remarks>
/// Betreiber-Auftrag 05.12.2026, wörtlich: „Audiosync Aufbereitung cachen für 3 tage 128mb ceiling."
/// und, nach dem ersten Entwurf mit einer Datei je Folge: „Eigene db für den audiofit cache."
/// <para>
/// WARUM ES DAS GIBT: der Tonvergleich dekodiert die Tonspur der Folge bei JEDEM Kandidaten neu —
/// gemessen am 05.12.2026 dauerte ein Tonvergleich im Median 22 s (min 14 s, max 73 s), und eine
/// Folge hat mehrere Kandidaten. Die Dekodierung hängt nur an Datei und Spur, nicht am Untertitel:
/// dieselbe Hüllkurve wird für den zweiten, dritten, vierten Kandidaten derselben Folge erneut
/// berechnet. Mit dieser Ablage rechnet jede Folge sie einmal und danach drei Tage nicht wieder.
/// </para>
/// <para>
/// WARUM EINE EIGENE DATEI: <c>&lt;Datenordner&gt;/audio-fit.sqlite</c>, getrennt vom Zustandsbestand
/// (<c>sub-scribe.sqlite</c>). Die Hüllkurven sind Verbrauchsmaterial — sie dürfen ohne Folgen für
/// Urteile, Sperren und Zähler verworfen werden, und sie sollen den Zustandsbestand weder aufblähen
/// noch dessen Sicherung verlangsamen. Ein Reset des Zustands fasst diese Datei nicht an.
/// </para>
/// <para>
/// WAS ABGELEGT WIRD: die Hüllkurve selbst (ein Wert je 20-ms-Fenster, 16 kHz, Sprechband) als
/// kleine Little-Endian-Fließkommazahlen — rund 144 KB je Stunde Material. Der Schlüssel ist der
/// Inhalt der Datei, nicht ihr Name: Pfad, Größe, Änderungszeit und Spur. Eine ersetzte Folge
/// (gleicher Name, anderer Inhalt) findet ihren alten Eintrag damit nicht mehr.
/// </para>
/// <para>
/// DIE ABLAGE IST EINE BEQUEMLICHKEIT, KEINE WAHRHEIT: jeder Lesefehler, jede fehlende Datei und
/// jede unerwartete Größe gilt als Fehltreffer, und ein Schreibfehler wird verschluckt. Eine
/// beschädigte Ablage darf den Abruf nie aufhalten.
/// </para>
/// </remarks>
public static class AudioFitCache
{
    private static Microsoft.Extensions.Logging.ILogger? _log;

    /// <summary>
    /// F-M990: haengt das Protokoll ein. Jeder Lese-, Schreib- und Loeschzugriff des Klang-Speichers
    /// bekommt eine Zeile — aber nur auf Debug, denn ein Lauf liest die Huellkurve je Datei.
    /// </summary>
    /// <param name="logger">Das Protokoll des Plugins.</param>
    public static void Attach(Microsoft.Extensions.Logging.ILogger? logger) => _log = logger;

    private static void Note(string template, params object?[] args)
        => Pipeline.LogUtil.Detail(_log, "[Sub Scribe-AudioFit] " + template, args);

    /// <summary>Kennung im Kopf jeder Hüllkurve; eine Änderung an der Berechnung hebt sie an.</summary>
    private const string Magic = "SSAF0001";

    /// <summary>
    /// Kennung der gezippten Form (Betreiber-Auftrag 06.12.2026: „Hüllkurve zippen"). Der Inhalt ist
    /// derselbe Kopf wie in <see cref="Magic"/>, nur gepackt abgelegt; alte Einträge bleiben lesbar.
    /// </summary>
    private const string MagicGzip = "SSAF0002";

    /// <summary>Länge des Kopfes: 8 Byte Kennung, 4 Byte Anzahl.</summary>
    private const int HeaderBytes = 12;

    private static readonly object Sync = new();

    /// <summary>
    /// Der Pfad der eigenen Datenbank, oder <c>null</c>, wenn das Plugin (noch) keine Datenablage kennt.
    /// </summary>
    /// <returns>Pfad, oder <c>null</c>.</returns>
    public static string? DatabasePath
    {
        get
        {
            try
            {
                string? data = Plugin.Instance?.DataFolderPath;
                return string.IsNullOrWhiteSpace(data) ? null : Path.Combine(data, "audio-fit.sqlite");
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Gültigkeitsdauer in Tagen (Betreiber-Vorgabe 05.12.2026: „3 tage"). Kommt aus der Konfiguration;
    /// fehlt sie, gilt die Vorgabe 3.
    /// </summary>
    public static int TtlDays
    {
        get
        {
            try
            {
                return Math.Clamp(Plugin.Instance?.Configuration?.QaDownloadAudioFitCacheDays ?? 3, 1, 365);
            }
            catch (Exception)
            {
                return 3;
            }
        }
    }

    /// <summary>
    /// Obergrenze der Ablage in Bytes (Betreiber-Vorgabe 05.12.2026: „128mb ceiling"). Kommt aus der
    /// Konfiguration; fehlt sie, gilt 128 MB.
    /// </summary>
    public static long MaxBytes
    {
        get
        {
            try
            {
                return Math.Clamp(Plugin.Instance?.Configuration?.QaDownloadAudioFitCacheMb ?? 128, 8, 4096) * 1024L * 1024L;
            }
            catch (Exception)
            {
                return 128L * 1024 * 1024;
            }
        }
    }

    /// <summary>
    /// Schlüssel eines Eintrags: Pfad, Größe, Änderungszeit und Spur. Der Name allein genügt nicht —
    /// eine neu geladene Folge trägt denselben Namen und eine andere Hüllkurve.
    /// </summary>
    /// <param name="mediaPath">Die Mediendatei.</param>
    /// <param name="audioMap">Die gelesene Spur, z. B. <c>0:a:0</c>.</param>
    /// <returns>Der Schlüssel.</returns>
    public static string Key(string mediaPath, string audioMap)
    {
        var info = new FileInfo(mediaPath);
        string roh = string.Join(
            "|",
            info.FullName ?? mediaPath,
            info.Exists ? info.Length.ToString(CultureInfo.InvariantCulture) : "0",
            info.Exists ? info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) : "0",
            audioMap,
            Magic);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(roh));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>
    /// Liest die Hüllkurve einer Datei, falls sie innerhalb der Gültigkeit liegt.
    /// </summary>
    /// <param name="mediaPath">Die Mediendatei.</param>
    /// <param name="audioMap">Die gelesene Spur.</param>
    /// <param name="levels">Die Hüllkurve, ein Wert je 20-ms-Fenster.</param>
    /// <returns>Wahr, wenn ein gültiger Eintrag gelesen wurde.</returns>
    public static bool TryRead(string mediaPath, string audioMap, out double[] levels)
    {
        levels = [];
        string? db = DatabasePath;
        if (db is null || !File.Exists(db))
        {
            return false;
        }

        try
        {
            string schluessel = Key(mediaPath, audioMap);
            using var cn = Open(db);
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "select written_utc, levels from audio_fit where key = $key";
            cmd.Parameters.AddWithValue("$key", schluessel);
            using SqliteDataReader leser = cmd.ExecuteReader();
            if (!leser.Read())
            {
                Note("read miss \"{Key}\" — no entry (F-M990)", schluessel);
                return false;
            }

            long geschrieben = leser.GetInt64(0);
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - geschrieben > TimeSpan.FromDays(TtlDays).TotalSeconds)
            {
                return false;
            }

            byte[] blob = (byte[])leser.GetValue(1);
            leser.Close();

            // F-M915: die gezippte Form trägt ihre Kennung erst nach dem Auspacken — gepackt sind es
            // die GZip-Kopfdaten. Alles andere gilt als Fehltreffer, alte Einträge der Form 0001
            // werden unverändert gelesen.
            blob = Entpacken(blob);
            if (blob.Length < HeaderBytes
                || !blob.AsSpan(0, 8).SequenceEqual(Encoding.ASCII.GetBytes(Magic)))
            {
                return false;
            }

            int count = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(8, 4));
            if (count <= 0 || blob.Length != HeaderBytes + (count * 4))
            {
                return false;
            }

            Note("read hit \"{Key}\" — {Count} value(s), written {Age:0.0} d ago (F-M990)",
                schluessel, count, (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - geschrieben) / 86400.0);
            var gelesen = new double[count];
            for (int i = 0; i < count; i++)
            {
                gelesen[i] = BinaryPrimitives.ReadSingleLittleEndian(blob.AsSpan(HeaderBytes + (i * 4), 4));
            }

            levels = gelesen;
            return true;
        }
        catch (Exception)
        {
            // Eine Ablage, die den Abruf aufhält, ist keine Ablage.
            return false;
        }
    }

    /// <summary>
    /// Legt die Hüllkurve ab und räumt danach auf (älter als die Gültigkeit, dann die ältesten
    /// Einträge bis unter die Obergrenze).
    /// </summary>
    /// <param name="mediaPath">Die Mediendatei.</param>
    /// <param name="audioMap">Die gelesene Spur.</param>
    /// <param name="levels">Die Hüllkurve.</param>
    /// <returns>Wahr, wenn der Eintrag geschrieben wurde.</returns>
    public static bool Store(string mediaPath, string audioMap, double[] levels)
    {
        if (levels.Length == 0)
        {
            return false;
        }

        string? db = DatabasePath;
        if (db is null)
        {
            return false;
        }

        try
        {
            byte[] roh = new byte[HeaderBytes + (levels.Length * 4)];
            Encoding.ASCII.GetBytes(Magic).CopyTo(roh, 0);
            BinaryPrimitives.WriteInt32LittleEndian(roh.AsSpan(8, 4), levels.Length);
            for (int i = 0; i < levels.Length; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(roh.AsSpan(HeaderBytes + (i * 4), 4), (float)levels[i]);
            }

            // F-M915 („Hüllkurve zippen"): abgelegt wird die gepackte Form, gemessen wird auch die
            // gepackte Größe — die Obergrenze soll den Platz auf der Platte begrenzen, nicht die
            // Größe vor dem Packen.
            byte[] blob = Packen(roh);

            string schluessel = Key(mediaPath, audioMap);
            using var cn = Open(db);
            using var cmd = cn.CreateCommand();
            cmd.CommandText =
                "insert into audio_fit (key, written_utc, bytes, levels) values ($key, $zeit, $bytes, $levels) "
                + "on conflict(key) do update set written_utc = $zeit, bytes = $bytes, levels = $levels";
            cmd.Parameters.AddWithValue("$key", schluessel);
            cmd.Parameters.AddWithValue("$zeit", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$bytes", blob.Length);
            cmd.Parameters.AddWithValue("$levels", blob);
            cmd.ExecuteNonQuery();

            Prune(cn);
            Note("write \"{Key}\" — {Count} value(s), {Bytes} B packed (F-M990)", schluessel, levels.Length, blob.Length);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Räumt die Ablage auf: alles älter als die Gültigkeit, danach die ältesten Einträge, bis die
    /// Summe unter der Obergrenze liegt. Wird beim Schreiben mitgerufen.
    /// </summary>
    /// <param name="cn">Die offene Verbindung.</param>
    /// <returns>Anzahl der gelöschten Einträge.</returns>
    internal static int Prune(SqliteConnection cn)
    {
        lock (Sync)
        {
            int entfernt = 0;
            try
            {
                long grenze = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)TimeSpan.FromDays(TtlDays).TotalSeconds;
                using (var alt = cn.CreateCommand())
                {
                    alt.CommandText = "delete from audio_fit where written_utc < $grenze";
                    alt.Parameters.AddWithValue("$grenze", grenze);
                    entfernt += alt.ExecuteNonQuery();
                }

                long summe;
                using (var gesamt = cn.CreateCommand())
                {
                    gesamt.CommandText = "select coalesce(sum(bytes), 0) from audio_fit";
                    summe = Convert.ToInt64(gesamt.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
                }

                long grenzeBytes = MaxBytes;
                while (summe > grenzeBytes)
                {
                    long weg;
                    string key;
                    using (var aeltester = cn.CreateCommand())
                    {
                        aeltester.CommandText = "select key, bytes from audio_fit order by written_utc asc limit 1";
                        using SqliteDataReader leser = aeltester.ExecuteReader();
                        if (!leser.Read())
                        {
                            break;
                        }

                        key = leser.GetString(0);
                        weg = leser.GetInt64(1);
                        leser.Close();
                    }

                    using var loeschen = cn.CreateCommand();
                    loeschen.CommandText = "delete from audio_fit where key = $key";
                    loeschen.Parameters.AddWithValue("$key", key);
                    entfernt += loeschen.ExecuteNonQuery();
                    summe -= weg;
                }
            }
            catch (Exception)
            {
                // Ein Aufräumen, das scheitert, ist kein Fehler des Abrufs.
            }

            return entfernt;
        }
    }

    /// <summary>
    /// F-M915: packt eine Hüllkurve mit GZip. Bei einem Fehler geht die rohe Form raus — eine
    /// ungepackte Zeile ist besser als keine.
    /// </summary>
    /// <param name="roh">Die Hüllkurve mit Kopf.</param>
    /// <returns>Die abzulegende Form.</returns>
    private static byte[] Packen(byte[] roh)
    {
        try
        {
            using var ziel = new MemoryStream();
            using (var zip = new System.IO.Compression.GZipStream(ziel, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
            {
                zip.Write(roh, 0, roh.Length);
            }

            return ziel.ToArray();
        }
        catch (Exception)
        {
            return roh;
        }
    }

    /// <summary>
    /// F-M915: packt eine gespeicherte Zeile aus, falls sie gepackt ist, und lässt alles andere, wie
    /// es ist. Eine unlesbare Zeile gilt als Fehltreffer.
    /// </summary>
    /// <param name="blob">Die gespeicherte Form.</param>
    /// <returns>Die Hüllkurve mit Kopf, oder eine leere Folge.</returns>
    private static byte[] Entpacken(byte[] blob)
    {
        if (blob.Length >= 8 && blob.AsSpan(0, 8).SequenceEqual(Encoding.ASCII.GetBytes(Magic)))
        {
            return blob;
        }

        try
        {
            using var quelle = new MemoryStream(blob);
            using var zip = new System.IO.Compression.GZipStream(quelle, System.IO.Compression.CompressionMode.Decompress);
            using var ziel = new MemoryStream();
            zip.CopyTo(ziel);
            return ziel.ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// F-M915 (Betreiber-Auftrag 06.12.2026: „Aufräumen für alle caches zusätzlich in den db refresh.
    /// Audio cache in den db refresh"): räumt die Ablage auf, ohne dass etwas geschrieben werden muss.
    /// <para>
    /// Bis hierher lief das Aufräumen NUR beim Schreiben mit — eine Ablage, die lange nichts Neues
    /// gesehen hat, hielt ihre alten Einträge also beliebig lange. Der Database Refresh ruft das jetzt
    /// zusätzlich auf; er läuft auch dann, wenn kein Abruf stattfindet.
    /// </para>
    /// </summary>
    /// <param name="dataFolder">Der Datenordner des Plugins.</param>
    /// <returns>Anzahl der entfernten Einträge; 0, wenn es nichts zu tun gab.</returns>
    public static int PruneFile(string? dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            return 0;
        }

        string db = Path.Combine(dataFolder, "audio-fit.sqlite");
        if (!File.Exists(db))
        {
            return 0;
        }

        try
        {
            using var cn = Open(db);
            return Prune(cn);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// F-M983 (Betreiber-Auftrag 12.12.2026: „Lücken schließen"): löscht die Mess-Ablage ganz.
    /// <para>
    /// Der Database Refresh prunt nur ABGELAUFENE Zeilen (<see cref="PruneFile"/>); ein „Reset all"
    /// ließ die Datei bis hierher stehen, obwohl es „alles vergessen" heißt — bis zu 128 MB Messungen
    /// zu Dateien, die es im Bestand nicht mehr gibt. Die Datei geht mit ihren WAL-Seiten, weil eine
    /// zurückbleibende <c>-wal</c> sonst auf die nächste Datei angewendet würde.
    /// </para>
    /// </summary>
    /// <param name="dataFolder">Der Datenordner des Plugins.</param>
    /// <returns>True, wenn eine Datei entfernt wurde.</returns>
    public static bool Clear(string? dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            return false;
        }

        string db = Path.Combine(dataFolder, "audio-fit.sqlite");
        bool weg = false;
        foreach (string path in new[] { db, db + "-wal", db + "-shm" })
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    Note("delete \"{File}\" — reset cleared the store (F-M990)", Path.GetFileName(path));
                    weg = true;
                }
            }
            catch (Exception)
            {
                // Eine gesperrte Datei ist kein Grund, den Reset zu verlieren.
            }
        }

        return weg;
    }

    /// <summary>
    /// Öffnet die eigene Datenbank und stellt das Schema sicher.
    /// </summary>
    /// <param name="path">Pfad der Datenbank.</param>
    /// <returns>Die offene Verbindung.</returns>
    private static SqliteConnection Open(string path)
    {
        var bauer = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate };
        var cn = new SqliteConnection(bauer.ConnectionString);
        cn.Open();
        using var einstellen = cn.CreateCommand();
        einstellen.CommandText =
            "pragma journal_mode=WAL; pragma busy_timeout=5000; pragma synchronous=NORMAL; "
            + "create table if not exists audio_fit ("
            + "key text primary key, written_utc integer not null, bytes integer not null, levels blob not null); "
            + "create index if not exists ix_audio_fit_written on audio_fit (written_utc);";
        einstellen.ExecuteNonQuery();
        return cn;
    }
}
