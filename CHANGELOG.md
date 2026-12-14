# Changelog

## 0.4.2
- Organisation GitHub déduite du dépôt du Plugin Manager lui-même quand elle n'est pas renseignée : les plugins sans adresse de dépôt sont retrouvés sans rien saisir.

## 0.4.1
- Mise à jour d'une copie locale (Packages/) plus ancienne que la dernière version publiée : remplacée par la version GitHub en un clic.
- Corrigé : en passant à GitHub, un fichier déjà ouvert dans une autre changelist était effacé du disque sans être marqué supprimé dans Perforce.

## 0.4.0
- Mises à jour GitHub : versions publiées (étiquettes vX.Y.Z) lues avec le git du poste, mise à jour ou retour à une version précédente via manifest.json et packages-lock.json dans une changelist Perforce numérotée.
- Le Plugin Manager se met à jour en premier.
- Passage d'une copie locale (Packages/) à la version GitHub identique.
- Publication d'une version : contrôle de la version et du changelog, commit, étiquette et envoi sur GitHub après confirmation.
- Déploiement d'un plugin installé depuis GitHub : ligne écrite dans le manifest du projet cible.

## 0.3.0
- Déploiement dans un autre projet Unity, option d'inclusion dans les builds release.
