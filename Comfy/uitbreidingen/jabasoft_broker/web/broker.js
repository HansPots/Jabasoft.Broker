// Jabasoft: maakt de map "broker" onder Models bruikbaar (zie ../__init__.py). De namen in die map zijn een
// indeling (video/model/...); hier krijgt elk model de waarde die in het laadblok hoort, zodat slepen of klikken
// het juiste blok maakt. Leunt op binnenwerk van de ComfyUI-app (de opslag "models" en "modelToNode"): gemaakt voor
// de vastgezette versie. Werkt het na een update niet meer, dan blijft de map een overzicht.
import { app } from "../../scripts/app.js";
import { api } from "../../scripts/api.js";

const MAP = "broker";
const bekend = new Map(); // naam in de boom -> model uit de broker
const geregistreerd = new Set();

function opslag(naam) {
    const pinia = document.getElementById("vue-app")?.__vue_app__?.config.globalProperties.$pinia;
    return pinia?._s.get(naam);
}

/** Per laadblok en invoer één "soort model", met het blok dat de app ervoor mag maken. */
function sleutelVoor(blokken, { blok, invoer }) {
    const sleutel = `jabasoft.${blok}.${invoer}`;
    if (!geregistreerd.has(sleutel)) {
        blokken.quickRegister(sleutel, blok, invoer);
        geregistreerd.add(sleutel);
    }
    return sleutel;
}

/** Past de net geladen regels van de map aan. De app maakt ze na het ophalen, dus zo nodig even opnieuw kijken. */
function koppel(pogingen = 50) {
    const bibliotheek = opslag("models");
    const blokken = opslag("modelToNode");
    if (!bibliotheek || !blokken) {
        console.warn("Jabasoft broker-map: opslag van de app niet gevonden; slepen uit de map werkt niet.");
        return;
    }

    let aangepast = 0;
    for (const regel of bibliotheek.models) {
        const model = regel.directory === MAP ? bekend.get(regel.file_name) : undefined;
        if (!model) {
            continue;
        }
        regel.directory = sleutelVoor(blokken, model);
        regel.file_name = model.waarde;
        regel.has_loaded_metadata = true; // er is niets extra's op te halen
        regel.updateSearchable();
        aangepast++;
    }

    if (aangepast === 0 && pogingen > 0) {
        setTimeout(() => koppel(pogingen - 1), 100);
    }
}

/** Een nieuw tekst-encoderblok met een model van de broker krijgt ook het type dat erbij hoort. */
function zetType(node) {
    const type = node.widgets?.find((w) => w.name === "type");
    if (!type || type.value !== type.options?.values?.[0]) {
        return; // geen type, of al iets anders gekozen
    }
    const model = [...bekend.values()].find(
        (m) => m.type && m.blok === node.comfyClass && node.widgets.some((w) => w.name === m.invoer && w.value === m.waarde),
    );
    if (model) {
        type.value = model.type;
        node.setDirtyCanvas?.(true, true);
    }
}

app.registerExtension({
    name: "jabasoft.brokerModellen",

    async init() {
        const ophalen = api.getModels.bind(api);
        api.getModels = async (map) => {
            const lijst = await ophalen(map);
            if (map === MAP) {
                for (const model of lijst) {
                    bekend.set(model.name, model);
                }
                setTimeout(koppel, 0);
            }
            return lijst;
        };
    },

    async setup() {
        // Ook zonder dat Models open is geweest weten welk type bij welke tekst-encoder hoort.
        for (const model of await api.getModels(MAP)) {
            bekend.set(model.name, model);
        }
    },

    nodeCreated(node) {
        if (!app.configuringGraph) {
            setTimeout(() => zetType(node), 0); // de waarde van een gesleept model komt net na het aanmaken
        }
    },
});
