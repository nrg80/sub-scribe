## 1. Tests of the seeder (§2)

**T48:** An on-arrival run works exactly the items that arrived (F-M233)

**T61:** The pipelines execute the queue item's work order (F-M244)

**T76:** The scan records loose subtitles as observations (F-M259)

**T81:** A dry run suppresses the media container rewrite for both directions (F-M263)

**T88:** An unlabelled loose subtitle is detected and renamed, and a taken combination takes the next slot (F-M278)


**T657:** Ein Scan baut einen Registry-Zugriff, nicht einen je Titel (F-M1075). **2 Pruefungen** in `endpoints`. Die erste verlangt `(_scanRegistry ??= new Registry.ContentHashRegistry(` an der Hash-Zeile des Seeders. Die zweite schliesst aus, dass dort wieder ein frischer Zugriff je Titel entsteht.
