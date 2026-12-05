# Contrôles réseau (ping, TCP, HTTP)

Supervise l'accessibilité des équipements IP sans intégration plus riche (commutateurs,
enregistreurs, caméras, automates, serveurs) et des points d'accès HTTP(S). Chaque cible devient
un équipement :

| Contrôle | Type d'équipement | Mesures |
|---|---|---|
| `icmp` (ping) | Hôte réseau | temps d'aller-retour (médiane), perte de paquets |
| `tcp` | Service TCP | temps de connexion |
| `http` | Point d'accès HTTP | code de statut, temps de réponse, contenu attendu, expiration du certificat |

## Mise en place

1. Ajoutez une connexion de type **Contrôles réseau**.
2. Réglez les valeurs par défaut (intervalle 30 s, délai 2 s, 3 échos, hors service après 3
   contrôles échoués, en service après 2 contrôles réussis, dégradé au-delà de 200 ms ou 20 % de
   perte).
3. Ajoutez les cibles dans le tableau, ou importez un CSV avec les colonnes `id, name, kind,
   address, port, parent, interval, timeout`.
4. Lancez le test de connexion : il contrôle jusqu'à cinq cibles. Les cibles inaccessibles ne sont
   que des avertissements.

## États

`unknown` → `down` après *hors service après* contrôles échoués consécutifs ; → `up` après *en
service après* contrôles réussis. Un contrôle lent, avec pertes ou contenu non conforme rend une
cible en service `degraded` immédiatement. Quand la cible dont elle **dépend** est hors service,
la cible est signalée `unknown` (raison `parentDown`) plutôt que `down` : un commutateur en panne
déclenche une alarme, pas une par équipement derrière lui.

## HTTP

- `expectedStatus` : plages et listes, par exemple `200-399` ou `200,204`.
- `contentMatch` : expression régulière recherchée dans les 64 premiers Ko (GET seulement).
- Confiance TLS : magasin système, AC personnalisée ou épinglage de clé publique. Les erreurs ne
  sont jamais ignorées.
- Les URL `http://` nécessitent **Autoriser HTTP non chiffré**.
- Les valeurs d'en-tête peuvent utiliser `{{secret}}`, remplacé par le **secret d'en-tête**
  (jamais journalisé).
- Un événement d'alerte certificat est émis une fois par jour à partir de *alerte certificat
  (jours)* avant l'expiration.

## Linux et ICMP

L'ICMP utilise les sockets ICMP non privilégiés quand `net.ipv4.ping_group_range` inclut le groupe
du service (l'installateur le règle), sinon l'utilitaire `ping`. Si aucun ne fonctionne, le test de
connexion indique *ICMP n'est pas autorisé sur cet hôte*.

## Diagnostics

`checkNow` (un contrôle brut), `traceroute` (échos à TTL limité, ≤ 60 s), `resolve` (DNS),
`summary` (nombre par état, contrôles sautés, durée moyenne d'un contrôle).
