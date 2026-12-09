# SNMP (commutateurs, onduleurs, capteurs)

Interroge les agents SNMP v1, v2c et v3, reçoit leurs traps et informs, et écrit les objets
modifiables (par exemple pour activer ou désactiver un port de commutateur). Chaque agent est un
serveur de la connexion, et l'agent lui-même est un équipement `agent` (type *Équipement de l'agent
SNMP*) qui porte sa durée de fonctionnement, ses redémarrages et ses notifications non associées.
Les profils transforment les objets MIB et les lignes de tables en équipements :

| Profil | MIB | Équipements |
|---|---|---|
| `generic-mib2` | SNMPv2-MIB | attributs de l'agent (description, nom, emplacement, contact), durée de fonctionnement |
| `if-mib-ports` | IF-MIB | un *port de commutateur* par interface : état, débit, trafic, erreurs ; activer/désactiver |
| `host-resources` | HOST-RESOURCES-MIB | processeurs et stockage |
| `ups-mib-rfc1628` | UPS-MIB | l'*onduleur* : source de sortie, batterie, autonomie, tensions, charge, alarmes |

## Mise en service

1. Ajoutez une connexion de type **SNMP**.
2. Dans **Jeux d'identifiants**, gardez `default` (v2c) ou ajoutez des jeux. Les secrets se saisissent
   par jeu : `community:<id>` en v1/v2c, `authKey:<id>` et `privKey:<id>` en v3.
3. Ajoutez les agents : adresse, version, jeu d'identifiants et profils (intervalle 60 s, délai 2 s,
   1 nouvelle tentative par défaut).
4. Lancez le test de connexion : il lit `sysDescr` sur cinq agents au plus, compte les lignes de
   chaque table de profil et vérifie le port des traps. Les agents inaccessibles ne sont que des
   avertissements ; les communautés v1/v2c sont signalées comme non chiffrées.

## États

Un agent qui ne répond plus est `offline` (raison `agentUnreachable`) et ses équipements `unknown`.
Des identifiants erronés le rendent `degraded` avec le défaut `configError` et une raison lisible
(par exemple *Wrong authentication key or protocol*). Les lignes disparues sont retirées après deux
interrogations.

## Traps et informs

Les traps sont reçus sur le port UDP 162 (partagé par toutes les connexions SNMP du nœud ; le paquet
nécessite la permission `inboundUdp`). Un trap appartient à l'agent dont l'adresse ou les **sources
de traps** correspondent à l'émetteur. Les profils associent les notifications connues
(linkDown/linkUp, alarmes d'onduleur) à des événements d'équipement ; les autres deviennent des
événements *Notification reçue* avec leurs variables. Les informs sont acquittés une fois
l'événement enregistré ; un inform répété est acquitté sans second événement. Les traps v3 doivent
utiliser l'utilisateur d'un jeu d'identifiants avec au moins son niveau de sécurité. Avec **Accepter
les sources inconnues**, les traps d'autres émetteurs vont au serveur `unknownSources`.

## MIB et profils du site

Collez les modules MIB des constructeurs dans **MIB du site** ; le diagnostic **Vérifier une MIB**
affiche d'abord le résultat de l'analyse. Les profils du site ont le même format que ceux fournis
(`profiles/*.json`).

## Diagnostics

`get`, `walk` (≤ 1 000 objets), `set` (journalisé pour l'audit), `importMib` (vérifier une MIB),
`lookup` (détails d'un objet MIB), `traps` (dernières notifications et leur sort) et `stats`
(requêtes, délais dépassés, traps par source).
