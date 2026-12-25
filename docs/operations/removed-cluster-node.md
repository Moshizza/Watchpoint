# A node was removed from the cluster

The other nodes no longer let it in. But it got every secret of the site when it joined, and it still has them:

- the **master key**, which opens the stored passwords of the site (integrations, mail, directories);
- the **key of the site CA**, with which it can make certificates the clients trust;
- the **database passwords**.

## The machine is yours, and stays yours

Erase its data folder (`C:\ProgramData\Watchpoint` or `/var/lib/watchpoint`) or its disk. Nothing needs to change. Acknowledge the warning in *System health* with
what you did.

## The machine is lost, stolen or was given away

Treat the secrets as known to others:

1. Change the **database passwords** and block the machine in the network. This comes first: with the password and the master key, the stored secrets can be read.
2. Change the **passwords and keys stored in Watchpoint** at their source (the systems behind the integrations, mail, directories), then in Watchpoint.
3. The **master key** and the **site CA** cannot be replaced by a command yet. Until they can, ask support before you go on.

Then acknowledge the warning with what you changed. Who acknowledged it, and why, is in the audit trail.
