# ADR-005 — A key in the chip of the server binds an offline licence

| | |
|---|---|
| Status | Proposed |
| Date | 2027-01-01 |
| Task | Issue #964 |
| Specs affected | [LIC §4, §5, §7, §8, §10](../specs/LIC-licensing.md), [DEP §4](../specs/DEP-deployment.md), [LPT](../specs/LPT-licensing-portal.md) |

## 1. Context

An offline licence names its servers by five hashed parts, of which three must match (LIC §5.2). Many servers have a TPM 2.0 chip, on the mainboard or in the processor, that can keep a key which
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

## 4. Decision (proposed)

1. **B on Windows, C on Linux**, behind one interface (the public key, or why there is none; sign). No package is added.
2. **No counter in the chip**, on neither system. The time and the records stay as in LIC §7.6 and §7.7.
3. **The licence names the key**: optional `chipKey` (SHA-256 of the public key) in an entry of `nodes`. The node signs a random value at its start and at every evaluation.
   For an entry with `chipKey` the key decides and the five parts do not count: a new disk or network card changes nothing. Without `chipKey` all stays as it is. An older
   version ignores the field and goes by the parts, which the licence has in any case.
4. **Who gets one**: a request carries the key of every node that has a chip and is a physical machine. The portal decides whether the licence names it.
5. **Without a chip, in a container or a virtual machine**: no key in the request, the licence goes by the parts as today. A virtual chip can move and be copied with its machine, so it is not
   used. The licence page says what the node has, why there is no key, and that an online-validated licence is the firmer choice there.

| What happens | What the site sees |
|---|---|
| The chip is cleared (also by some firmware updates), a new mainboard, a new server; a new processor, when the chip is a part of it | `FootprintMismatch`: 14 days of full use, a message that says what happened, and the request for a new licence (Rehost) one click away. The request has the new key |
| The chip does not answer, or the service may not use it | The same finding, which ends by itself when it answers again |
| A disk or a network card is replaced, a backup restored on the same server | Nothing |
| The database or the server's disk moves to another server | As a new server |
| A cluster | Each node has its own key; the request names all of them (`node_footprints` gets a column). A node whose key the licence does not have is `NodeNotLicensed` as today; the others are not touched |

## 5. Consequences and what is open

- **The portal comes first**: it refuses a request with a field that it does not know. A portal with this field has to run before a version that sends it is given to clients. The portal
  also has to put the field into the licence. Both are changes in `src/portal`, in a task of their own, and there belongs also the check of the chip maker's certificate.
- **T11.03**: on Linux the service needs the group of the device (`SupplementaryGroups=tss`). On Windows the installer may have to make the key.
- **Tests**: `swtpm` in CI on Linux for all the cases above, a fake for both systems; real chips on both systems are a row in [`real-machines.md`](../tests/real-machines.md).
- **Size**: about 600 lines with tests, one pull request.

Sources: [command blocking](https://learn.microsoft.com/en-us/windows/win32/tbs/command-blocking),
[owner password](https://learn.microsoft.com/en-us/windows/security/hardware-security/tpm/change-the-tpm-owner-password),
[platform provider](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.cngprovider.microsoftplatformcryptoprovider),
[firmware updates](https://learn.microsoft.com/en-us/windows/security/operating-system-security/data-protection/bitlocker/faq),
[copied virtual chips](https://knowledge.broadcom.com/external/article/452119/regenerating-unique-vtpm-endorsement-key.html),
[`Microsoft.TSS`](https://www.nuget.org/packages/microsoft.tss).
