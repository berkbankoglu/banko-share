## Banko Share 0.6.3: imleç fare takılı olmayan bilgisayarda gerçekten görünür

Kurulu sürüm bu güncellemeyi kendiliğinden alır. Hemen almak için **Uygulama → Şimdi kontrol et** seçin.

### Değişiklikler

- **İmleci Banko Share çizer:** 0.6.2'nin açtığı Fare Tuşları, Windows 11'in güncel sürümünde imleci geri getirmedi. Artık Windows imleci göstermediğinde Banko Share imleci kendisi çiziyor.
  - Tıklamaları geçiren, odak almayan, her zaman üstte duran küçük bir pencere imlecin olduğu yerde durur ve imlecin biçimini gösterir (ok, el, bekleme, boyutlandırma). Biçimi çizilemeyen imleçlerde (ör. metin imleci) ok gösterilir.
  - Fare takılı olmayan bilgisayarda hep, faresi olan bilgisayarda yalnızca diğer bilgisayardan kontrol edilirken çalışır. Bir program imleci kendisi gizlese bile imleç görünür kalır.
  - Başlat menüsünün ve Alt+Tab ekranının üstünde görünmez; Windows onları her pencerenin üstünde tutar.
  - Şifre ve kilit ekranı bölümü de aynısını yapar.
- Kayıt, açılışta bilgisayarda kaç fare aygıtı olduğunu da yazar.

Bu bir geliştirme önizlemesidir. Windows kod imzalama sertifikası henüz yoktur.