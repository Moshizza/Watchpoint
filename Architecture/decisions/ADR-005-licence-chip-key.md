# ADR-005 — A key in the chip of the server binds an offline licence

| | |
|---|---|
| Status | Accepted |
| Date | 2027-01-01 |
| Task | Issue #964 |
| Specs affected | [LIC §4, §5, §7, §8, §10](../specs/LIC-licensing.md), [DEP §4](../specs/DEP-deployment.md), [LPT](../specs/LPT-licensing-portal.md) |

## 1. Context

An offline licence names its servers by five hashed parts, of which three must match (LIC §5.2). Many servers have a TPM 2.0 chip, on the mainboard or in the processor, that can
keep a key which
never leaves it. The licence shall name that key. Questions: which library, on Windows and Linux; whether a counter in the chip can back the time and the records;
and what happens to an honest client when the chip is missing, cleared or replaced.

## 2. Options for the library

| Option | Age and upkeep | Native parts | Systems |
|---|---|---|---|
| A. `Microsoft.TSS` 2.1.1 | Last release June 2019, built for .NET Core 2.0; loads on .NET 10. 515 KB for every command of the chip | `tbs.dll`; on Linux the chip's device, or `libtss2-tcti-tabrmd` | Windows, Linux x64 and arm; no arm64 build. Licence: the package only points to a file in its repository, not confirmed |
| B. `CngKey` of .NET with the "Microsoft Platform Crypto Provider" | Part of .NET and of Windows; no package | none of ours | Windows only |
| C. Our own three commands (make the key, sign, forget it) | About 100 lines, a standard that does not change; ours to keep | none: the kernel's device `/dev/tpmrm0` | Linux, every processor |
| D. `tpm2-tss` through our own bindings | Maintained | A native library for each distribution and processor | Linux |

## 3. What was tried

Option C as a throwaway program against `swtpm` 0.7.3 (a TPM 2.0 in software) on Ubuntu 24.04:

| Case | Result |
|---|---|
| Key made from a fixed template, ECDSA P-256 | .NET verifies its signature; 1 to 16 ms |
| The chip started again | The same key, without anything stored on the disk |
| Another chip, or the same one cleared | Another key |
| The chip has an owner password | No key can be made: as without a chip |

Not tried: a real chip, and option B. Microsoft's pages were read through a search only; they do not say whether the account of the service
(`NT SERVICE\Watchpoint`) may make a key of the machine.

**The counter.** Windows keeps no owner password since version 1607, blocks commands by a fixed list, and no supported way for a program to
make a counter of its own was found.

## 4. Decision

1. **B on Windows, C on Linux**, behind one interface (the key, or why there is none). No package is added. On Linux it is used. **On Windows it is built but off**, by one constant,
   until it was tried with a real chip (the row in [`real-machines.md`](../tests/real-machines.md)).
2. **No counter in the chip**, on neither system. The time and the records stay as in LIC §7.6 and §7.7.
3. **The licence names the key**: optional `chipKey` (SHA-256 of the public key) in an entry of `nodes`. The chip signs a random value at every evaluation of the licence, the first
   one at the start.
   For an entry with `chipKey` the key decides and the five parts are only shown: a new disk or network card changes nothing. Without `chipKey` all stays as it is.
4. **Who gets one**: a request carries the key of every node that has a chip and is a physical machine. The portal carries it into the licence.
5. **Without a chip, in a container or a virtual machine**: no key in the request, the licence goes by the parts as today. A virtual chip can move and be copied with its machine,
   so it is not
   used. The licence page says what the node has and why there is no key. An online-validated licence is the firmer choice there; the page names it only when sites can have one.

Where the key is differs: on Linux the chip makes the same key each time from a fixed template, and nothing is stored. Windows stores a key made through its provider itself, in a
file that only
the same chip can use. What the table says of Windows follows from that; it was not tried.

| What happens | Linux | Windows |
|---|---|---|
| The chip is cleared (also by some firmware updates); a new mainboard or server; a new processor, when the chip is a part of it | Another key | Another key |
| The chip is switched off in the firmware settings, and the licence has a `chipKey` | No key until it is switched on again | The same |
| The chip is switched on later, and the licence has no `chipKey` | Nothing | Nothing |
| The system is installed anew on the same server | The same key | **Another key**: the file is gone |
| An image of the disk is restored on the same server | The same key | The same key, when the image is younger than the key; otherwise **another key** |
| The service runs under another account | The same key, when the account may use the device | The key belongs to the machine. When the account may not open it: no key until it may |
| The chip does not answer, or the service may not use it | No key until it answers | The same |
| A disk or a network card is replaced, a backup of Watchpoint is restored on the same server | Nothing | Nothing |
| The database or the server's disk moves to another server | As a new server | As a new server |

**Another key or no key, and the licence has one: `FootprintMismatch`.** 14 days of full use; a message that names the likely cause (the chip was cleared or switched off, or the
mainboard was changed) and the
one step, the request for a new licence (Rehost), which is one click away and has the new key. It ends by itself when the licensed key is back.

**In a cluster** each node has its own key, and the request names all of them (`node_footprints` gets a column). A node whose key the licence does not have is `NodeNotLicensed`, as
today, with the same
message; the others are not touched.

## 5. Consequences and what is open

- **The portal** accepts `chipKey` in a request and carries it into the licence, in the same pull request. In the portal's phase, the portal checks the chip maker's certificate.
- **T11.03**: on Linux the service needs the group of the device (`SupplementaryGroups=tss`); without it the licence goes by the parts. On Windows the installer may have to make
  the key.
- **Tests**: `swtpm` in CI on Linux for the key, a fake for what the site sees; real chips on both systems are a row in [`real-machines.md`](../tests/real-machines.md).

Sources: [command blocking](https://learn.microsoft.com/en-us/windows/win32/tbs/command-blocking),
[owner password](https://learn.microsoft.com/en-us/windows/security/hardware-security/tpm/change-the-tpm-owner-password),
[platform provider](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.cngprovider.microsoftplatformcryptoprovider),
[firmware updates](https://learn.microsoft.com/en-us/windows/security/operating-system-security/data-protection/bitlocker/faq),
[copied virtual chips](https://knowledge.broadcom.com/external/article/452119/regenerating-unique-vtpm-endorsement-key.html),
[`Microsoft.TSS`](https://www.nuget.org/packages/microsoft.tss).
