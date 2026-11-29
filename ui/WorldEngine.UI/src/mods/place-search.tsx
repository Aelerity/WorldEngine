import { useState } from "react";
import { bindTriggerWithArgs, bindValue, useValue } from "cs2/api";
import styles from "./place-search.module.css";

// Bindings come from PlaceSearchSystem in the Mod. One search is sent per press of Search.
const group = "worldEngine";
const searchBusy$ = bindValue<boolean>(group, "placeSearchBusy", false);
const searchResults$ = bindValue<string>(group, "placeSearchResults", "");
const searchMessage$ = bindValue<string>(group, "placeSearchMessage", "");
const placeSearch = bindTriggerWithArgs<[string]>(group, "placeSearch");

interface Place { latitude: string; longitude: string; type: string; name: string; }

// One result per line: latitude TAB longitude TAB type TAB display name.
const parsePlaces = (text: string): Place[] =>
    text.split("\n").filter(line => line.length > 0).map(line => {
        const [latitude, longitude, type, name] = line.split("\t");
        return { latitude, longitude, type, name };
    });

// The placeholder and button label come from the panel's view (Core's PanelTexts).
interface PlaceSearchProps { placeholder: string; searchLabel: string; onPick: (latitude: string, longitude: string, name: string) => void; }

export const PlaceSearch = ({ placeholder, searchLabel, onPick }: PlaceSearchProps) => {
    const [query, setQuery] = useState("");
    const busy = useValue(searchBusy$);
    const message = useValue(searchMessage$);
    const places = parsePlaces(useValue(searchResults$));
    const search = () => { if (!busy && query.trim()) placeSearch(query.trim()); };

    return (
        <div>
            <div className={styles.search}>
                <input value={query} placeholder={placeholder}
                    onChange={e => setQuery(e.target.value)}
                    onKeyDown={e => { if (e.key === "Enter") search(); }} />
                <button className={busy || !query.trim() ? `${styles.button} ${styles.off}` : styles.button} disabled={busy || !query.trim()} onClick={search}>{searchLabel}</button>
            </div>
            {message && <p className={styles.message}>{message}</p>}
            {places.length > 0 && (
                <div className={styles.results}>
                    {places.map((place, index) => (
                        <button key={index} className={styles.result} onClick={() => onPick(place.latitude, place.longitude, place.name)}>
                            <div>{place.name}</div>
                            <div className={styles.detail}>{`${place.type}, ${place.latitude}, ${place.longitude}`}</div>
                        </button>
                    ))}
                </div>
            )}
        </div>
    );
};
