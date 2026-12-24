# Third-party components

Master Control Dock is licensed under GPL-3.0-or-later. It builds on the
following components; every version is pinned exactly in
`Directory.Packages.props`.

| Component | Version | License |
|---|---|---|
| Microsoft.WindowsAppSDK | 2.4.0 | Microsoft Software License (redistributable) |
| Microsoft.Windows.SDK.BuildTools | 10.0.26100.6584 | Microsoft Software License |
| Microsoft.Windows.CsWin32 | 0.3.321 | MIT |
| CommunityToolkit.Mvvm | 8.4.2 | MIT |
| Microsoft.Extensions.DependencyInjection | 10.0.0 | MIT |
| Microsoft.Extensions.Logging | 10.0.0 | MIT |
| Microsoft.Extensions.Hosting | 10.0.0 | MIT |
| Microsoft.Extensions.Hosting.WindowsServices | 10.0.0 | MIT |
| System.Management | 10.0.11 | MIT |
| RAMSPDToolkit | 1.6.1 | MPL-2.0 |
| BlackSharp.Core (brought by RAMSPDToolkit) | 1.2.0 | MPL-2.0 |
| Microsoft.CodeAnalysis.BannedApiAnalyzers | 4.14.0 | MIT |
| xunit | 2.9.3 | Apache-2.0 |
| Shouldly | 4.3.0 | BSD-3-Clause |
| Microsoft.Extensions.TimeProvider.Testing | 9.10.0 | MIT |

## The sensor service

`MasterControlDock.Sensors.exe` is a single file with everything it uses
compiled into it:

- [RAMSPDToolkit](https://github.com/Blacktempel/RAMSPDToolkit) and
  [BlackSharp.Core](https://github.com/Blacktempel/BlackSharp), copyright
  Florian K., which read the memory modules. Their code is used unchanged and
  is available at those addresses under the
  [Mozilla Public License 2.0](https://www.mozilla.org/MPL/2.0/). The WinRing0
  driver that RAMSPDToolkit carries is left out.
- `IntelMSR`, a module of
  [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) by namazso, which
  reads the processor's temperature and power. Unchanged and signed by its
  author, LGPL-2.1; it is kept with its licence in
  `src/MCD.SensorHost/Resources/PawnIO`. The modules for the memory bus come
  inside RAMSPDToolkit.

The PawnIO driver itself is not included. Whoever wants these readings installs
it from [its author's page](https://pawnio.eu/).

## Hugeicons

The icons on the dock come from the [Hugeicons](https://hugeicons.com/) free
set, MIT licensed, fetched through [Iconify](https://iconify.design/). The SVG
sources are kept in `assets/icons-src/` and turned into path data by
`tools/fetch_icons.py`, so a build needs no network and a change to the set is a
diff rather than a mystery.

## Inno Setup Chinese messages

`build/languages/ChineseSimplified.isl` is the Simplified Chinese message file
of [Inno Setup](https://jrsoftware.org/isinfo.php), kept unchanged from its
repository (tag `is-6_7_1`, maintained there by Zhenghan Yang) because the
compiler does not ship it. The installer is built with Inno Setup, whose own
licence permits this use and redistribution of the language files.

## HyperHeadset

How a HyperX Cloud Flight S dongle is asked for the headset's charge - the
request's header, the command number and where the answer sits in the reply
- comes from [HyperHeadset](https://github.com/LennardKittner/HyperHeadset)
by Lennard Kittner, MIT licensed. No code is taken; the layout is
re-implemented in `src/MCD.Interop/Machine/HyperXDongle.cs`.

## Vorssaint

The Claude app's file of usage percentages says nothing about when a limit
resets. How that is worked out from the percentages alone follows
[Vorssaint](https://github.com/vorssaint/vorssaint-utils), copyright 2026
Vorssaint, GPL-3.0-or-later, rewritten in `src/MCD.Core/Usage/ClaudeUsage.cs`.

## Microsoft PowerToys

Parts of the dock window, the AppBar protocol and the visual metrics are adapted
from [microsoft/PowerToys](https://github.com/microsoft/PowerToys) under the MIT
license. The full notice is in `licenses/PowerToys-MIT.txt`; `docs/upstream.md`
lists which of our files came from which of theirs.

The MIT license grants no trademark rights. Master Control Dock uses neither the
PowerToys name nor its icons, and is not affiliated with or endorsed by
Microsoft.

## Optional external sensor sources

Master Control Dock reads CPU package temperature and fan speeds from HWiNFO or
LibreHardwareMonitor **if the user has already installed and started one of
them**. Neither is bundled, installed, or offered for download by this program,
and it is fully functional without either. Everything else — GPU temperature,
drive temperatures, and CPU/GPU/memory/disk/network load — comes from Windows
and from the graphics driver's own user-mode libraries.
