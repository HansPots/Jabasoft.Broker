"""Jabasoft: onder Models in de ComfyUI-app een map "broker" met precies de modellen die de werkstromen van de
broker (Comfy/werkstromen) gebruiken, ook de GGUF-bestanden: die slaat het gewone paneel over.

De lijst wordt bij elke aanvraag opnieuw uit de werkstromen gelezen, ingedeeld als broker/<groep>/<soort>/<bestand>.
Er komen geen modellen bij op schijf. web/broker.js zorgt dat slepen uit de map het juiste laadblok maakt.

ComfyUI vindt deze map via extra_model_paths.yaml (custom_nodes). Gemaakt voor de vastgezette versie van ComfyUI
(zie D:\\AI\\ComfyUI\\versies.txt): na een update opnieuw proberen.
"""

from __future__ import annotations

import json
import logging
from pathlib import Path

import folder_paths
from server import PromptServer

MAP = "broker"
WERKSTROMEN = Path(__file__).resolve().parents[2] / "werkstromen"
MODELBESTANDEN = (".gguf", ".safetensors", ".sft", ".pth", ".pt", ".ckpt", ".bin")
SOORTEN = {
    "unet_name": "model",
    "lora_name": "lora",
    "clip_name": "tekst-encoder",
    "clip_name1": "tekst-encoder",
    "clip_name2": "tekst-encoder",
    "vae_name": "vae",
}


def _groep(naam: str, meta: dict) -> str:
    """"groep" uit _jabasoft als het sjabloon die noemt, anders afgeleid uit de naam van de werkstroom."""
    if meta.get("groep"):
        return meta["groep"]
    if "bewerk" in naam or "kontext" in naam:
        return "bewerken"
    if "i2v" in naam or "flf2v" in naam or "video" in naam:
        return "video"
    return "overig"


def _ruis(waarde: str) -> str:
    """Wan heeft een model voor hoge en een voor lage ruis; vooraan in de naam, anders vallen ze in het paneel weg."""
    plat = waarde.lower().replace("_", "").replace("-", "")
    return "hoge ruis - " if "highnoise" in plat else "lage ruis - " if "lownoise" in plat else ""


def modellen() -> list[dict]:
    """Elk model uit de werkstromen: de plek in de boom, het laadblok, de invoer en de waarde die daar hoort."""
    gevonden: dict[str, dict] = {}
    for pad in sorted(WERKSTROMEN.glob("*.json")):
        try:
            werkstroom = json.loads(pad.read_text(encoding="utf-8-sig"))
        except (OSError, ValueError) as fout:
            logging.warning("Jabasoft broker-map: %s niet gelezen (%s)", pad.name, fout)
            continue

        groep = _groep(pad.stem, werkstroom.get("_jabasoft", {}))
        for knoop in werkstroom.values():
            if not isinstance(knoop, dict) or "class_type" not in knoop:
                continue

            blok = knoop["class_type"]
            invoeren = knoop.get("inputs", {})
            for invoer, waarde in invoeren.items():
                if not isinstance(waarde, str) or not waarde.lower().endswith(MODELBESTANDEN):
                    continue

                soort = "tussenbeelden" if blok == "RIFE VFI" else SOORTEN.get(invoer, "overig")
                delen = waarde.replace("\\", "/").split("/")
                naam = f"{groep}/{soort}/{_ruis(waarde)}{delen[-1]}"
                if naam in gevonden and gevonden[naam]["waarde"] != waarde:
                    naam = f"{groep}/{soort}/{' - '.join(delen)}"

                model = {"name": naam, "pathIndex": 0, "blok": blok, "invoer": invoer, "waarde": waarde}
                # Bij een tekst-encoder hoort ook het type (wan, flux): zonder dat laadt het blok verkeerd.
                if "CLIP" in blok and isinstance(invoeren.get("type"), str):
                    model["type"] = invoeren["type"]
                gevonden.setdefault(naam, model)

    return [gevonden[naam] for naam in sorted(gevonden)]


def _voeg_map_toe() -> None:
    """Een map zonder eigen schijfpaden; de inhoud komt uit modellen() in plaats van uit het doorzoeken van mappen."""
    beheer = PromptServer.instance.model_file_manager
    gewoon = beheer.get_model_file_list

    def lijst(folder_name: str):
        return modellen() if folder_name == MAP else gewoon(folder_name)

    beheer.get_model_file_list = lijst

    # Bovenaan in het paneel: de app houdt de volgorde van deze tabel aan (dezelfde tabel, alleen opnieuw gevuld).
    bestaand = dict(folder_paths.folder_names_and_paths)
    folder_paths.folder_names_and_paths.clear()
    folder_paths.folder_names_and_paths[MAP] = ([], set())
    folder_paths.folder_names_and_paths.update(bestaand)


_voeg_map_toe()

NODE_CLASS_MAPPINGS: dict = {}
WEB_DIRECTORY = "./web"
__all__ = ["NODE_CLASS_MAPPINGS", "WEB_DIRECTORY"]
