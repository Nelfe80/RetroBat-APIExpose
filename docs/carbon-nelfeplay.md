# Personnaliser les vues NelfePlay de Carbon

Sur RetroBat 8.4.1, les fichiers de cette extension se trouvent dans `emulationstation/.emulationstation/themes/es-theme-carbon/nelfeplay/`. Les mettre dans le dossier du **thème actif** avec le binaire APIExpose correspondant. Le kit Windows suit cette arborescence. Il ajoute les compositions à l’installation Carbon existante. Garder le `theme.xml` de Carbon et ses ressources. Un autre thème peut reprendre seulement les fichiers dont il veut personnaliser le rendu.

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

Les deux vues latérales sont dessinées par APIExpose dans le PNG du décor RetroBat au départ de la partie. RetroArch affiche ce décor. Les régions `leftPlayer` et `rightPlayer` décrivent la zone de la fiche **dans sa propre place**. Les places 1 et 3 occupent la bande gauche, 2 et 4 la droite, selon les places occupées. Le centre vidéo garde sa transparence. Le fichier `.info` continue à décrire les marges calculées pour le jeu et l’écran réels. Une ROM sans place pour ces bandes, un profil multi-écran ou un recadrage spécifique garde son parcours habituel. Le fichier de thème ne change ni le format du jeu ni les ports de manette.

Les avertissements et les annonces conservent les règles du module qui les affiche, y compris leur durée, les conditions d’apparition et la gestion du focus. Le PlayerDeck conserve ses propres vues. Les fichiers de décor de partie concernent l’image jouée sur la borne ; le film exporté et ses incrustations ont leur propre composition.

## Dans le frontend et au changement de partie

Les vues `world-scoring`, `multiplayer`, `adventure` et `challenges` habillent les volets. Les sous-vues `speedruns`, `records`, `training`, `mass-run` et `ghosts` peuvent être spécialisées. Les volets ES conservent leurs composants natifs pour les onglets, le défilement, la sélection et l’aide manette. La largeur du volet et le nombre de colonnes visibles sont configurables. Les cellules supplémentaires restent accessibles dans la fiche de la ligne. Les menus Windows utilisent leur charte de repli et les couleurs que la vue définit.

Les fichiers `launch` et `results` définissent les régions du cadre, de l’en-tête et des joueurs. Les fichiers `notification` et `message` concernent la notification passive et la boîte de message du frontend. Pour le fonctionnement des vues natives, voir [Afficher NelfePlay dans EmulationStation](native-presentation.md). Les panneaux dessinés par APIExpose pendant le jeu peuvent lire le thème sur une installation ES classique.

## Modifier une vue

Chaque fichier déclare `"version": 1`. Les rôles acceptés pour un écran figurent dans son fichier Carbon livré. Une valeur omise utilise le réglage du composant. Les couleurs acceptent `RRGGBB` et `RRGGBBAA`, avec l’alpha en dernier. Les couleurs déclarées dans les variables de Carbon, par exemple `${baseColor}`, suivent le choix global `ThemeColorSet` ou sa première palette par défaut. Les repères de place et les états de jeu gardent leur signification.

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
