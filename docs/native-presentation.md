# Afficher NelfePlay dans EmulationStation

APIExpose peut envoyer ses vues NelfePlay au moteur de présentation du fork ES. Les classements, invitations, états des salles, réglages de fantômes et décisions de revanche proviennent des services habituels d’APIExpose. ES dessine la vue et renvoie le geste de la manette avec l’identifiant de la ligne et de l’instance qui l’a reçu.

Les vues Carbon suivent la palette et les polices du menu actif. Sur un ES annonçant `PresentationMenuFonts: true`, APIExpose peut attribuer le rôle `title` ou `body` aux textes des scènes et notifications. La sélection du fichier de police appartient à ES. APIExpose omet le rôle à l’ouverture et à chaque mise à jour lorsqu’un ancien frontend accepte ces vues avec son jeu de champs d’origine. Les panneaux de liste utilisent déjà les polices du menu. [Personnaliser Carbon et choisir l’habillage](carbon-nelfeplay.md)

## Activer sur une borne de test

1. Utiliser une installation RetroBat existante avec le DataPack habituel. Pour le kit Windows de validation, arrêter ES et APIExpose, sauvegarder les binaires remplacés et copier les dossiers `emulationstation` et `plugins` du kit à la racine de cette installation. Le fichier `BUILD-INFO.json` identifie les trois composants et leurs empreintes.
2. Dans les réglages d’ES, activer le service HTTP local et `ExternalFrontendApi`. Pour un fichier `es_settings.cfg`, ce dernier réglage est `<bool name="ExternalFrontendApi" value="true" />`. Vérifier sur la borne que `http://127.0.0.1:1234/caps` annonce les capacités requises.
3. Dans `plugins/APIExpose/appsettings.json`, fusionner le bloc ci-dessous dans le fichier de la borne et garder ses autres valeurs. Le contrôleur ES doit être actif. Relancer ES et APIExpose.
4. Sur un jeu pris en charge et présent dans le DataPack, utiliser le geste NelfePlay habituel depuis les options du jeu. Le volet s’attache au menu de cette sélection. Une entrée de collection utilise le chemin de la ROM source. Pour revenir au rendu habituel, passer `NativePresentation.Enabled` à `false` et rouvrir le panneau.

```json
{
  "ApiExpose": {
    "EsController": {
      "Enabled": true,
      "NativePresentation": {
        "Enabled": true,
        "WorldScoring": true,
        "Multiplayer": true,
        "Adventure": true,
        "Challenges": true,
        "Scenes": true,
        "Choices": true,
        "Notifications": true,
        "ThemeData": true
      }
    }
  }
}
```

La configuration distribuée laisse `NativePresentation.Enabled` à `false`. Chaque famille peut être désactivée individuellement. Le mode test et le backend `dry-run` excluent les présentations natives.

| Réglage | Ce qu’APIExpose envoie à ES |
| --- | --- |
| `WorldScoring` | Onglets, rangs, scores, événements et actions contextuelles du jeu sélectionné. |
| `Multiplayer` | Listes du salon, places et états des joueurs, portraits locaux disponibles, choix de personnage et aides issues du modèle. |
| `Adventure` | Liste des aventures, fiche et joueurs des écrans représentables. |
| `Challenges` | Défis, speedruns, groupes, fiche, choix de fantômes et réglages, disponibilité des salles Mass Run. Les onglets dépendent du contenu du jeu. |
| `Scenes` | Bilan compatible d’une rencontre Multiplayer lancée via ES et revenue dans ES. La revanche repasse par la salle après confirmation. |
| `Choices` | Choix interactifs d’une présentation structurée. Les messages ordinaires à acquitter passent par la commande ES `/messagebox`. Les choix de fantômes appartiennent au panneau Défis. |
| `Notifications` | Surimpressions structurées du frontend. Les notifications ordinaires passent toujours par la commande ES `/notify` et utilisent la notification du thème ES. |
| `ThemeData` | Champs du jeu sélectionné pour un thème qui utilise les liaisons externes. |

Les listes et les cartes adoptent le thème de navigation d’ES. Les animations de podium, le cadrage des portraits et le médaillon vocal peuvent différer de la présentation WinForms. Dans un bilan natif, Retour ferme directement l’écran.

Les modèles qui exigent une capture d’aventure, un partage des dégâts, un compte à rebours animé, ou un écran devant RetroArch utilisent le rendu Windows. C’est aussi le cas d’une liste qui dépasse les limites du protocole. Les écrans de départ synchronisé, d’attente de replay et les bilans dépourvus d’une session ES corrélée suivent leur parcours existant. L’option indépendante `NativeMultiplayerLaunch` commande le lancement avec cœur, rôle et ports imposés. Pour essayer également les bilans natifs, activer ce lancement sur un profil compatible. [Contrat de lancement](native-multiplayer-launch.md)

## Contrat entre APIExpose et ES

Sur le port de bouclage, APIExpose vérifie `Events: 2` puis la capacité de la surface. Un volet NelfePlay requiert `NativePanels: 3`, `DockedPanel`, `DynamicComponentTree` et `InputActionMap`. Les scènes, surimpressions et valeurs de thème utilisent respectivement `PresentationScene: 1`, `PresentationOverlay: 1` et `ThemeDataBindings: 1`. Avec ES classique ou si une capacité manque, le panneau, le message ou le lancement utilise son parcours habituel.

Le panneau porte la séquence de sélection et, lorsque les options du jeu sont ouvertes, leur instance. APIExpose attend l’événement d’ouverture, recoupe les retours avec l’époque et l’instance, puis vérifie la ligne dans le modèle courant avant d’appliquer une action. Le volet est actualisé sur place. Dans les options Extended, gauche donne la manette au volet. Au bord du dernier onglet, droite la rend au menu lorsque la vue courante utilise ce geste pour en sortir. La perte d’une réponse après soumission laisse le temps au bail d’expirer avant toute présentation de remplacement. Une déconnexion et un geste explicite de revanche ont des effets distincts.

Les champs du thème sont limités à la sélection courante. Le thème peut par exemple employer `{external:nelfeplay.game.title}` dans un texte. Lorsqu’APIExpose reconnaît ce jeu, `nelfeplay.game.available` vaut `true` et `nelfeplay.game.title` donne son nom de catalogue. Après réception d’un état de salle valide, `nelfeplay.game.rooms` et `nelfeplay.game.invitations` indiquent les nombres correspondant à ce jeu et à cette version du contenu. Une valeur absente signale qu’elle est inconnue. Les identifiants de connexion restent dans APIExpose.

Le workflow **NelfePlay native views on Windows** fournit le kit de validation et les traces du journal ES. Il utilise les binaires du fork ES et d’emulatorLauncher sur RetroBat 8.4.1. La suite **CI** couvre les régressions API et les cas de repli.

Pour personnaliser les panneaux latéraux en jeu, les avertissements, Reacts et les autres vues du thème par défaut, voir [Personnaliser les vues NelfePlay de Carbon](carbon-nelfeplay.md).
