# Caméras IP (ONVIF, RTSP)

Caméras qui ne dépendent pas d'un système de gestion vidéo. Chaque caméra est un équipement du type *Caméra*.

## Mise en place

1. Créez dans chaque caméra un utilisateur pour Watchpoint, avec le rôle *opérateur*. Beaucoup de caméras ont une liste d'utilisateurs propre à ONVIF.
2. Ajoutez une connexion du type **Caméras IP**. Sous **Jeux d'identifiants**, gardez `default` ou ajoutez des jeux, et saisissez pour
   chacun les secrets `user:<id>` et `password:<id>`.
3. Ajoutez les caméras : avec leur adresse (type `onvif`), ou avec l'adresse de leur flux (type `rtsp`). N'écrivez jamais un utilisateur ou
   un mot de passe dans une adresse.
4. Les caméras sans HTTPS nécessitent **Autoriser HTTP sans chiffrement**. Pour une caméra ayant son propre certificat, saisissez l'empreinte de clé publique.
   Enregistrée et démarrée sans caméra, la connexion peut les rechercher : **Diagnostics**, **Rechercher des caméras**. Elle trouve celles des
   réseaux du nœud.
5. Lancez le test de connexion. Il essaie les cinq premières caméras et indique que faire pour la première qui ne fonctionne pas.

## États

| État | Signification |
|---|---|
| `online` | La caméra répond. Le défaut `clockDrift` : son horloge est fausse de plus de 10 s. |
| `degraded`, `configError` | Elle répond, mais les paramètres sont faux : mot de passe, certificat, profil. |
| `degraded`, `commFail` | Elle répond, mais ONVIF, le flux vidéo ou les événements ne fonctionnent pas. |
| `offline` | Trois fois de suite sans réponse. Elle est de nouveau interrogée après 1 à 5 minutes. |

Après un mot de passe refusé, Watchpoint attend 2, 4, 8 … 60 minutes avant de réessayer, afin que la caméra ne bloque pas l'utilisateur.
Un nouveau mot de passe dans les paramètres est essayé immédiatement.

## Événements

Activez **Événements** pour une caméra afin de recevoir ses mouvements, ses entrées et, si elle le permet, l'autoprotection. Ce sont des
événements de l'équipement, utilisables dans les règles d'alarme et les automatisations. La détection de mouvement se règle dans la
caméra. Une connexion vers la caméra reste ouverte pour cela : ne l'activez que là où les événements servent.
