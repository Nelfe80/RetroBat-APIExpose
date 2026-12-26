# Sorties MSOP dans APIExpose

Le fournisseur MAME existant écoute en tant que client TCP local sur le port 8000.
Activer GameEventsManager et MameOutputsEnabled. Conserver un seul serveur sur ce port.

* MAME 0.200 à 0.288 avec MSOP v9 actif et compatible avec la ROM, utiliser le mode network.
* MAME 0.289 et suivants avec MSOP v9, utiliser le relais officiel MESH, sortie MAME none ou console. Vérifier que MESH indique le plugin connecté et sert le port 8000. En mode network, MAME occupe ce port et seules les sorties natives y sont visibles.
* Sans plugin, les sorties natives continuent à fonctionner en mode network.

Voir [MSOP](https://github.com/djGLiTCH/MSOP) et le [manuel du relais](https://github.com/djGLiTCH/MESH/blob/main/docs/MESH-USER-MANUAL.md).
APIExpose ne distribue ni ne configure ces logiciels. Il ne se connecte pas au port privé du plugin.

Dans /ws/arcade, surveiller mame.output.changed. La source reste mame.network.
Exemple de signal, horodatage omis, avec la convention JSON camelCase du client.

    {"key":"MSOP_P2_Ammo","value":7,"msop":{"player":2,"name":"Ammo"}}

Les clés MSOP_ globales ont un joueur nul. Le préfixe indique une convention de nommage, sans authentifier le producteur. Lampes natives et clés inconnues restent disponibles en brut. Aucun second événement synthétique ni pilotage de solénoïde. Seuls les signaux numériques entiers sont traités. Une correspondance LedManager doit encore cibler la clé brute pour allumer une sortie.
Le cache est vidé sur mame_start ou mame_stop explicite.

## Test isolé

Arrêter le serveur local sur le port 8000 avant le test. Exécuter depuis la racine avec le SDK .NET 8.

    dotnet run --project tests/MsopSmoke

Le test démarre un serveur sur le loopback et vérifie le fournisseur réel et son bus de capture. Pour la validation sur borne, comparer une lampe native et une valeur MSOP affichée par le relais avec le flux arcade, puis changer de jeu et contrôler le cache.
