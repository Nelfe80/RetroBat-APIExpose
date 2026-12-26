# MSOP et U-Shoot dans APIExpose

## MAME 0.289 et suivants sans MESH (expérimental)

Le [plugin stateoutput 9.4.5](https://github.com/djGLiTCH/MSOP/blob/134050183b512a68ae6e2ef674e9e0b76e36b209/updates/plugin/MSOP-PLUGIN-STABLE.zip) ne peut plus créer ses propres sorties via Lua sur MAME 0.289. Il ouvre lui-même une connexion TCP locale vers un récepteur. APIExpose peut tenir ce rôle pour ses propres consommateurs. Il ne réémet pas le flux vers les clients TCP de MESH et ne remplace ni la base ni le plugin MSOP.

1. Installer le plugin officiel dans plugins/stateoutput et activer stateoutput dans MAME en conservant les autres plugins. Vérifier la compatibilité de la ROM. APIExpose ne modifie aucun fichier MSOP.
2. Dans appsettings.json, fusionner ces clés dans ApiExpose.GameEventsManager, en conservant les autres réglages. Vérifier aussi l’activation des sorties MAME dans RetroBat.

       {
         "Enabled": true,
         "MameOutputsEnabled": true,
         "MsopRelay": { "Enabled": true }
       }

3. Fermer MESH si son relais écoute sur 8004. Redémarrer APIExpose avant de lancer MAME. Vérifier /api/v1/outputs/msop (listening puis connected). Le service écoute exclusivement sur 127.0.0.1. Le chemin par défaut est RetroBat/emulators/mame/plugins/stateoutput/plugin.json. MsopRelay.Manifest permet un chemin absolu différent. MsopRelay.Port prime sur relayport du manifeste, puis vient 8004 par défaut. Le port doit correspondre au plugin. En cas de conflit, libérer le port et redémarrer APIExpose. Le client historique reste actif.
4. Premier essai conseillé avec les options MAME -plugins -plugin stateoutput -output none. Le plugin relaie alors aussi les sorties natives qu’il connaît. Sur 0.289 leur couverture dépend de sa base. Pour garder les sorties natives de MAME, conserver -output network sur 8000 en complément du relais MSOP sur 8004 pour la même ROM. En mode direct APIExpose laisse le réglage output existant intact.
5. Contrôler /api/v1/outputs/mame puis /ws/arcade (mame.output.changed, source msop.relay pour le flux direct). Vérifier une lampe et une valeur MSOP, la pause, la sortie et un changement de ROM. Exemple de données partielles

       {"key":"MSOP_P2_Ammo","value":7,"msop":{"player":2,"name":"Ammo"}}

Les clés entières restent disponibles en brut pour les règles LED. Le nom ne garantit pas la provenance. Aucune commande automatique de solénoïde.

## Compatibilité

Supprimer MsopRelay ou passer Enabled à false puis redémarrer pour retrouver le comportement antérieur. Par défaut aucune écoute supplémentaire. MAME seul, MAME jusqu’à 0.288 avec MSOP compatible en mode network ou un relais MESH déjà configuré peuvent continuer de fournir le flux TCP sur 8000. Un seul serveur à la fois sur ce port.

Pour [U-Shoot](https://github.com/argonlefou/U-Shoot/blob/b195b8f2b913fcdede84a2b0e169509b3100fef0/UsCore/MameOutput/Network/Net_OutputHelper.cs), activer sa sortie réseau locale sur 8000 et définir NetworkSource à "UShoot" dans ApiExpose.GameEventsManager. Redémarrer. Les événements ushoot.network conservent leur clé et ajoutent les métadonnées uShoot. Retirer cette option pour MAME. Ne pas utiliser les deux producteurs simultanément.

## Tests avec le SDK .NET 8, ports locaux libres

    dotnet run --project tests/MsopSmoke

Pour éprouver la réception avec le ZIP officiel de confiance et Python équipé de lupa, lancer dans deux terminaux, attendre READY MSOP avant la seconde commande.

    dotnet run --project tests/MsopSmoke -- --plugin
    python tests/MsopSmoke/plugin_probe.py MSOP-PLUGIN-STABLE.zip

Le second test exécute le Lua original avec une API MAME simulée (0.289, le2, output none) et une socket réelle. Il ne valide ni une ROM en jeu ni la couverture des sorties natives.
