window.cityFlyLanguage = {
    get() {
        let language = "pt-BR";
        try {
            if (localStorage.getItem("cityFlyLanguage") === "en") language = "en";
        } catch { }
        this.apply(language);
        return language;
    },
    set(language) {
        this.apply(language);
        try {
            localStorage.setItem("cityFlyLanguage", language);
        } catch { }
    },
    apply(language) {
        document.documentElement.lang = language;
    },
    setTitle(title) {
        document.title = title;
    }
};

window.cityFlyStorage = {
    getLastCity() {
        try {
            return localStorage.getItem("cityFlyLastCity") || "";
        } catch {
            return "";
        }
    },
    setLastCity(id) {
        try {
            if (id) localStorage.setItem("cityFlyLastCity", id);
        } catch { }
    },
    getRecentCities() {
        try {
            const raw = localStorage.getItem("cityFlyRecentCities");
            const parsed = raw ? JSON.parse(raw) : [];
            return Array.isArray(parsed) ? parsed.filter(item => typeof item === "string") : [];
        } catch {
            return [];
        }
    },
    addRecentCity(id) {
        if (!id) return [];
        try {
            const list = [id, ...this.getRecentCities().filter(item => item !== id)].slice(0, 5);
            localStorage.setItem("cityFlyRecentCities", JSON.stringify(list));
            return list;
        } catch {
            return [];
        }
    }
};

window.cityFlyLanguage.get();
