## Banko Share 0.6.1: bağlantı takılmalarının nedenini yakalama

Kurulu sürüm bu güncellemeyi kendiliğinden alır. Hemen almak için **Uygulama → Şimdi kontrol et** seçin.

### Değişiklikler

- **Kopma nedeni:** Bağlantı koptuğunda kayıt artık nedenini yazar, ör. "3 sn veri gelmedi" ya da "karşı taraf bağlantıyı kesti".
- **Takılma kaydı:** İki bilgisayar arasında 0,8 saniyeden uzun veri gelmezse ya da gönderim yavaşlarsa kayda "Ağ takıldı" satırı düşer. İmlecin diğer bilgisayarda takıldığı anlar böylece görünür.
- **Diğer bilgisayarın kaydı:** Böyle bir takılmadan 15 saniye sonra diğer bilgisayarın kaydı kendiliğinden alınır (en fazla 10 dakikada bir). Kayıt klasörüne `karşı-…-takılma-….log` adıyla yazılır; son beşi tutulur.
- **Kanca bekçisi:** Banko Share imleci kendisi taşıdığında ya da kilit ekranında imleç oynatıldığında artık boş yere kancaları yeniden kurmaz.

0.6.0'dan beri Banko Share isteğe bağlı olarak şifre ve kilit ekranında da çalışır (**Uygulama** sayfası).

Bu bir geliştirme önizlemesidir. Windows kod imzalama sertifikası henüz yoktur.