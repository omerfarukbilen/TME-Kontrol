// LED: 1 sn yanık -> göz kırpma (kısa söner, yanar) -> 1 sn yanık -> tekrar
const int LED = LED_BUILTIN;  // Uno/Nano/Mega'da D13

void setup() {
  pinMode(LED, OUTPUT);
}

void loop() {
  digitalWrite(LED, HIGH);
  delay(1000);

  digitalWrite(LED, LOW);   // göz kırpma
  delay(120);
  digitalWrite(LED, HIGH);
  delay(120);

  delay(1000);              // yanık kalmaya devam: toplam yaklaşık 1 sn
}
