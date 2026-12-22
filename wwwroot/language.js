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
        document.title = language === "en" ? "City Fly | Flights over your city" : "City Fly | Voos sobre sua cidade";
    }
};

window.cityFlyLanguage.get();
