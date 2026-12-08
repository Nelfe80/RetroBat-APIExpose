# Personnaliser les vues NelfePlay de Carbon

Sur RetroBat 8.4.1, les fichiers de cette extension se trouvent dans `emulationstation/.emulationstation/themes/es-theme-carbon/nelfeplay/`. Les mettre dans le dossier du **thème actif** avec le binaire APIExpose correspondant. Le kit Windows suit cette arborescence. Il ajoute les compositions à l’installation Carbon existante. Garder le `theme.xml` de Carbon et ses ressources. Un autre thème peut reprendre seulement les fichiers dont il veut personnaliser le rendu.

## Choisir l’habillage

Par défaut, APIExpose lit les vues du thème actif. Avec Carbon, les titres et les noms de joueurs utilisent Cabin Bold, les légendes utilisent Cabin Regular. Le menu de Carbon fournit le fond gris charbon, les tons de texte et le dégradé de sélection. Le réglage de palette dans ES fournit les accents : changer de palette dans Carbon change aussi les vues NelfePlay. Le cadre, les icônes et les polices référencés par les vues se trouvent déjà dans Carbon.

Pour activer la présentation d’origine des modules, régler `ApiExpose.NelfePlay.UseNelfePlayArtwork` à `true` dans `plugins/APIExpose/appsettings.json`. Modifier la valeur dans le bloc existant en conservant les autres réglages. À `false`, les vues suivent à nouveau le thème sélectionné dans ES. Rouvrir le panneau ; pour un décor de jeu, lancer une nouvelle partie. Ce réglage porte sur la présentation. Les actions, les invitations, le classement et la négociation des capacités ES restent gérés par leurs services.

Les ressources de référence sont celles d’[es-theme-carbon pour RetroBat](https://github.com/RetroBat-Official/es-theme-carbon/blob/d9629d1a2aa9970c1c9b6089f10724d756b25ca9/views/menu.xml). Le kit installe les vues complémentaires. Les ressources artistiques de Carbon sont fournies par l’installation du thème.

## Pendant une partie

| Fichier JSON | Éléments personnalisables |
| --- | --- |
| `versus-ingame` | Cartes des joueurs dans les bandes latérales du décor compétitif, espace de chaque carte, taille du portrait, filet, voiles et couleurs. |
| `multiplayer-ingame` | Composition indépendante des bandes latérales coop, y compris les quatre places. |
| `ingame-warning` | Bandeau d’avertissement envoyé par APIExpose, par exemple lorsqu’une option maintenue hors règlement empêche le classement du score. Zone du bandeau, fond, dégradé, textes et opacité. |
| `challenge-announce` et `challenge-result` | Annonce du défi et résultat. Cadre, titre, objectif, conditions, compte à rebours ou résultat. L’inscription avec QR suit la phase d’annonce. |
| `challenge-hud` | Position et habillage du cartouche d’objectif de score pendant le défi. |
| `reacts` | Légende des réactions, charge, mot de réaction et couleurs de la surimpression de direct ou replay. |
| `replay-playback`, `live-contest` | Barre de lecture, marqueurs et densité du replay. Cartes et bandeaux du Live Contest. |
| `toast` | Fond, en-tête, bord et tailles de texte des notifications Windows du service de toast. |

Les deux vues latérales sont dessinées par APIExpose dans le PNG du décor RetroBat au départ de la partie. RetroArch affiche ce décor. Les régions `leftPlayer` et `rightPlayer` décrivent la zone de la fiche **dans sa propre place**. Les places 1 et 3 occupent la bande gauche, 2 et 4 la droite, selon les places occupées. Le centre vidéo garde sa transparence. Le fichier `.info` continue à décrire les marges calculées pour le jeu et l’écran réels. Pour les décors, le lanceur RetroBat exige également un rapport largeur/hauteur d’écran d’au moins 1,4. Un écran 4:3 conserve donc la présentation habituelle. Une ROM sans place pour ces bandes, un profil multi-écran ou un recadrage spécifique garde son parcours habituel. Le fichier de thème ne change ni le format du jeu ni les ports de manette.

Une pause interdite, une tentative de speedrun annulée ou un temps hors classement utilisent `ingame-warning` lorsque l’API dessine le bandeau. Le départ et la réussite du défi utilisent le bandeau ordinaire de `live-contest`. Le départ de l’hôte qui ferme la partie en ligne, un replay dont la fidélité est incertaine et un message de plateforme de niveau `critical` admis pendant un temps mort utilisent également `ingame-warning`.

Les avertissements et les annonces conservent les règles du module qui les affiche, y compris leur durée, les conditions d’apparition et la gestion du focus. Le PlayerDeck conserve ses propres vues. Les fichiers de décor de partie concernent l’image jouée sur la borne ; le film exporté et ses incrustations ont leur propre composition.

## Dans le frontend et au changement de partie

Les vues `world-scoring`, `multiplayer`, `adventure` et `challenges` habillent les volets. Les sous-vues `speedruns`, `records`, `training`, `mass-run` et `ghosts` peuvent être spécialisées. Les volets ES conservent leurs composants natifs pour les onglets, le défilement, la sélection et l’aide manette. La largeur du volet se règle avec `numbers.widthPercent` (60 dans Carbon). Le volet Windows respecte aussi la place disponible à gauche du menu ES. Le nombre de colonnes visibles est configurable. Les cellules supplémentaires restent accessibles dans la fiche de la ligne. Les menus Windows utilisent leur charte de repli et les couleurs que la vue définit.

Avec la capacité facultative `PanelRichRows` du fork ES, World Scoring transmet les groupes du classement, le mouvement du rang, le score, le replay, la certification et le clear. Les salons partagent la même mesure de latence en millisecondes avec leurs versions Windows. Une mesure inconnue laisse l’emplacement vide. Les compteurs de salle et les réglages de fantômes utilisent les valeurs du panneau actif. Avec un ES qui accepte uniquement les lignes standard, APIExpose continue d’envoyer ses cellules et sa fiche habituelles.

Les fichiers `launch` et `results` définissent les régions du cadre, de l’en-tête et des joueurs. APIExpose confie les notifications ordinaires et les messages à acquitter aux commandes ES `/notify` et `/messagebox`. ES les dessine avec ses composants habituels. Les fichiers `notification` et `message` servent aux présentations structurées demandées explicitement. Une liste de choix reste un panneau interactif. Pour le fonctionnement des vues natives, voir [Afficher NelfePlay dans EmulationStation](native-presentation.md). Les panneaux dessinés par APIExpose pendant le jeu peuvent lire le thème sur une installation ES classique.

## Modifier une vue

Chaque fichier déclare `"version": 1`. Les rôles acceptés pour un écran figurent dans son fichier Carbon livré. Une valeur omise utilise le réglage du composant. Les couleurs acceptent `RRGGBB` et `RRGGBBAA`, avec l’alpha en dernier. Les couleurs déclarées dans les variables de Carbon, par exemple `${baseColor}`, suivent le choix global `ThemeColorSet` ou sa première palette par défaut. Les clés `fonts` et `images` contiennent des chemins relatifs au dossier du thème, par exemple `art/fonts/Cabin-Bold.ttf` ou `art/frame.png`. Les repères P1 à P4 et les libellés d’état restent visibles quand la palette change.

Exemple de `versus-ingame.json` pour élargir les marges internes de chaque carte et éclaircir son texte secondaire :

```json
{
  "version": 1,
  "regions": {
    "leftPlayer":  { "x": 0.08, "y": 0.03, "w": 0.84, "h": 0.94 },
    "rightPlayer": { "x": 0.08, "y": 0.03, "w": 0.84, "h": 0.94 }
  },
  "colors": { "secondary": "D2DAE2" },
  "numbers": { "portraitScale": 0.90 }
}
```

Les régions ont une origine en haut à gauche et des dimensions de 0 à 1, relatives à leur conteneur. L’en-tête et les joueurs d’une scène sont relatifs à `content`. Les fenêtres de jeu utilisent leur zone de présentation sur le moniteur concerné. Les réglages numériques ont des bornes propres à chaque vue. Un fichier absent, illisible ou de version inconnue laisse le moteur utiliser sa présentation habituelle. Après modification, rouvrir la vue ; pour les bandes latérales, lancer une nouvelle partie afin que le décor soit régénéré.
